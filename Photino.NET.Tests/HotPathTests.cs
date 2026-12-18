using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using Photino.NET;
using Xunit;

namespace Photino.NET.Tests;

[CollectionDefinition("Console", DisableParallelization = true)]
public sealed class ConsoleCollection
{
}

/// <summary>
///     Covers the hot-path changes that can be checked without a native window: script callback
///     pre-checks, scheme response body marshaling, and logging guards.
/// </summary>
[Collection("Console")]
public class HotPathTests
{
    private const string ScriptResultType = "__photino_execute_script_result";

    private static string ScriptMessage(string rest) =>
        $"{{\"type\":\"{ScriptResultType}\",{rest}}}";

    private static ConcurrentDictionary<string, TaskCompletionSource<object>> PendingScriptTasks(PhotinoWindow window) =>
        (ConcurrentDictionary<string, TaskCompletionSource<object>>)typeof(PhotinoWindow)
            .GetField("_scriptExecutionTasks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(window)!;

    [Theory]
    [InlineData("hello")]
    [InlineData("{\"type\":\"app_event\",\"value\":1}")]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("__photino_execute_script_result")]
    public void Ordinary_messages_are_not_script_execution_results(string message)
    {
        var window = new PhotinoWindow();

        try
        {
            Assert.False(window.TryHandleScriptExecutionCallback(message));
        }
        finally
        {
            window.MarkClosed();
        }
    }

    [Fact]
    public void A_message_with_the_marker_but_the_wrong_type_stays_an_app_message()
    {
        var window = new PhotinoWindow();

        try
        {
            var message = $$"""{"type":"app","text":"{{ScriptResultType}}"}""";

            Assert.False(window.TryHandleScriptExecutionCallback(message));
        }
        finally
        {
            window.MarkClosed();
        }
    }

    [Fact]
    public async Task A_script_result_with_json_completes_the_pending_task()
    {
        var window = new PhotinoWindow();

        try
        {
            var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingScriptTasks(window)["abc"] = pending;

            var message = ScriptMessage("\"id\":\"abc\",\"success\":true,\"resultKind\":\"json\",\"result\":{\"value\":42}");

            Assert.True(window.TryHandleScriptExecutionCallback(message));
            Assert.True(pending.Task.IsCompletedSuccessfully);

            var result = Assert.IsType<Dictionary<string, object>>(await pending.Task);
            Assert.Equal(42d, Assert.IsType<double>(result["value"]));
        }
        finally
        {
            window.MarkClosed();
        }
    }

    [Fact]
    public async Task A_script_result_with_undefined_result_completes_with_null()
    {
        var window = new PhotinoWindow();

        try
        {
            var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingScriptTasks(window)["undef"] = pending;

            var message = ScriptMessage("\"id\":\"undef\",\"success\":true,\"resultKind\":\"undefined\",\"result\":null");

            Assert.True(window.TryHandleScriptExecutionCallback(message));
            Assert.True(pending.Task.IsCompletedSuccessfully);
            Assert.Null(await pending.Task);
        }
        finally
        {
            window.MarkClosed();
        }
    }

    [Fact]
    public async Task A_script_error_faults_the_pending_task()
    {
        var window = new PhotinoWindow();

        try
        {
            var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingScriptTasks(window)["bad"] = pending;

            var message = ScriptMessage(
                "\"id\":\"bad\",\"success\":false,\"error\":{\"name\":\"TypeError\",\"message\":\"boom\",\"stack\":\"at <anonymous>\"}");

            Assert.True(window.TryHandleScriptExecutionCallback(message));
            Assert.True(pending.Task.IsFaulted);

            var exception = await Assert.ThrowsAsync<ApplicationException>(() => pending.Task);
            Assert.Equal("TypeError: boom", exception.Message);
        }
        finally
        {
            window.MarkClosed();
        }
    }

    [Fact]
    public async Task A_reordered_json_script_result_is_still_handled()
    {
        var window = new PhotinoWindow();

        try
        {
            var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingScriptTasks(window)["order"] = pending;

            var message = $"{{ \"id\": \"order\", \"success\": true, \"type\" : \"{ScriptResultType}\", \"resultKind\": \"json\", \"result\": true }}";

            Assert.True(window.TryHandleScriptExecutionCallback(message));
            Assert.Equal(true, await pending.Task);
        }
        finally
        {
            window.MarkClosed();
        }
    }

    [Fact]
    public void A_memory_stream_body_uses_its_buffer_segment()
    {
        var backing = new byte[] { 9, 1, 2, 3, 4, 8 };
        var stream = new MemoryStream(backing, 1, 4, false, true);

        var answer = ReadAndFreeResponse(PhotinoWindow.Respond(new PhotinoResourceResponse { Body = stream }));

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, answer.Body);
    }

    [Fact]
    public void A_memory_stream_body_starts_at_its_current_position()
    {
        var stream = new MemoryStream(new byte[] { 1, 2, 3, 4 }) { Position = 1 };

        var answer = ReadAndFreeResponse(PhotinoWindow.Respond(new PhotinoResourceResponse { Body = stream }));

        Assert.Equal(new byte[] { 2, 3, 4 }, answer.Body);
    }

    [Fact]
    public void A_memory_stream_with_an_origin_and_position_uses_both()
    {
        var backing = new byte[] { 0xEE, 0xDD, 10, 20, 30, 40, 50, 0xCC };
        var stream = new MemoryStream(backing, 2, 5, false, true) { Position = 2 };

        var answer = ReadAndFreeResponse(PhotinoWindow.Respond(new PhotinoResourceResponse { Body = stream }));

        Assert.Equal(new byte[] { 30, 40, 50 }, answer.Body);
    }

    [Fact]
    public void A_non_public_memory_stream_falls_back_to_stream_reading()
    {
        var backing = new byte[] { 0xEE, 10, 20, 30, 40, 0xCC };
        var stream = new MemoryStream(backing, 1, 4, false, false);

        var answer = ReadAndFreeResponse(PhotinoWindow.Respond(new PhotinoResourceResponse { Body = stream }));

        Assert.Equal(new byte[] { 10, 20, 30, 40 }, answer.Body);
    }

    [Fact]
    public void An_empty_memory_stream_body_has_zero_length()
    {
        var answer = ReadAndFreeResponse(PhotinoWindow.Respond(new PhotinoResourceResponse
        {
            Body = new MemoryStream()
        }));

        Assert.Empty(answer.Body);
    }

    [Fact]
    public void A_missing_body_has_zero_length()
    {
        var answer = ReadAndFreeResponse(PhotinoWindow.Respond(new PhotinoResourceResponse()));

        Assert.Empty(answer.Body);
    }

    [Fact]
    public void A_non_memory_stream_is_read_and_disposed()
    {
        var stream = new NonMemoryStream(new byte[] { 5, 6, 7 });

        var answer = ReadAndFreeResponse(PhotinoWindow.Respond(new PhotinoResourceResponse
        {
            Headers = "Content-Type: application/test",
            Body = stream
        }));

        Assert.Equal(new byte[] { 5, 6, 7 }, answer.Body);
        Assert.True(stream.IsDisposed);
        Assert.Equal("application/test", answer.ContentType);
    }

    [Fact]
    public void Disabled_logging_does_not_write_send_message()
    {
        var window = new PhotinoWindow();
        var original = Console.Out;
        var output = new StringWriter();

        try
        {
            window.LogVerbosity = 0;
            Console.SetOut(output);

            Assert.Throws<ApplicationException>(() => window.SendWebMessage("hello"));
            Assert.Equal("", output.ToString());
        }
        finally
        {
            Console.SetOut(original);
            window.MarkClosed();
        }
    }

    [Fact]
    public void Enabled_logging_writes_send_message()
    {
        var window = new PhotinoWindow();
        var original = Console.Out;
        var output = new StringWriter();

        try
        {
            window.LogVerbosity = 1;
            Console.SetOut(output);

            Assert.Throws<ApplicationException>(() => window.SendWebMessage("hello"));
            Assert.Contains(".SendWebMessage(hello)", output.ToString());
        }
        finally
        {
            Console.SetOut(original);
            window.MarkClosed();
        }
    }

    [Fact]
    public async Task SendWebMessageAsync_reports_an_uninitialized_window_through_its_task()
    {
        var window = new PhotinoWindow();

        try
        {
            window.LogVerbosity = 0;

            await Assert.ThrowsAsync<ApplicationException>(() => window.SendWebMessageAsync("hello"));
        }
        finally
        {
            window.MarkClosed();
        }
    }

    private static (int Status, string ContentType, string Headers, byte[] Body, string FilePath) ReadAndFreeResponse(
        IntPtr pointer)
    {
        var response = Marshal.PtrToStructure<CppWebResourceResponse>(pointer);

        try
        {
            var body = new byte[Math.Max(response.BodyLength, 0)];
            if (body.Length > 0)
                Marshal.Copy(response.Body, body, 0, body.Length);

            return (
                response.StatusCode,
                response.ContentType == IntPtr.Zero ? "" : Marshal.PtrToStringAuto(response.ContentType) ?? "",
                response.Headers == IntPtr.Zero ? "" : Marshal.PtrToStringAuto(response.Headers) ?? "",
                body,
                response.FilePath == IntPtr.Zero ? "" : Marshal.PtrToStringAuto(response.FilePath) ?? "");
        }
        finally
        {
            if (response.ContentType != IntPtr.Zero)
                Marshal.FreeCoTaskMem(response.ContentType);
            if (response.Headers != IntPtr.Zero)
                Marshal.FreeCoTaskMem(response.Headers);
            if (response.Body != IntPtr.Zero)
                Marshal.FreeCoTaskMem(response.Body);
            if (response.FilePath != IntPtr.Zero)
                Marshal.FreeCoTaskMem(response.FilePath);
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private sealed class NonMemoryStream : Stream
    {
        private readonly byte[] _bytes;
        private int _offset;

        public NonMemoryStream(byte[] bytes) => _bytes = bytes;

        public bool IsDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(count, _bytes.Length - _offset);
            Array.Copy(_bytes, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
