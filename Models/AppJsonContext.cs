using System.Text.Json.Serialization;

namespace AppleMusicDC.Models;

internal sealed record DiscordHandshakePayload(int v, string client_id);

internal sealed record DiscordTimestamps(long start, long end);

internal sealed record DiscordAssets(string large_image, string large_text);

internal sealed record DiscordActivity(
    int type,
    string details,
    string state,
    DiscordTimestamps? timestamps,
    DiscordAssets? assets);

internal sealed record DiscordSetActivityArgs(int pid, DiscordActivity activity);

internal sealed record DiscordSetActivityPayload(string cmd, DiscordSetActivityArgs args, string nonce);

internal sealed record DiscordClearActivityArgs(int pid, DiscordActivity? activity);

internal sealed record DiscordClearActivityPayload(string cmd, DiscordClearActivityArgs args, string nonce);

internal sealed record DiscordEmptyPayload;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DiscordHandshakePayload))]
[JsonSerializable(typeof(DiscordSetActivityPayload))]
[JsonSerializable(typeof(DiscordEmptyPayload))]
internal sealed partial class DiscordIpcJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(DiscordClearActivityPayload))]
internal sealed partial class DiscordClearJsonContext : JsonSerializerContext;
