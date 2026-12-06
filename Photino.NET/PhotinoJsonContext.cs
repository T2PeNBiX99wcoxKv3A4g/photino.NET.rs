using System.Text.Json.Serialization;

namespace Photino.NET;

/// <summary>
///     The library serializes exactly one thing: the strings it pastes into the JavaScript wrapper it
///     evaluates. A source-generated context keeps that out of the reflection-based path, which
///     trimming and Native AOT cannot compile.
/// </summary>
[JsonSerializable(typeof(string))]
internal sealed partial class PhotinoJsonContext : JsonSerializerContext;
