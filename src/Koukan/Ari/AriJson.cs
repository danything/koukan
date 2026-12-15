using System.Text.Json;
using System.Text.Json.Serialization;

namespace Koukan.Ari;

// ARI (Asterisk REST Interface) の JSON のうち、段階 1 で読むものだけ。名前は ARI の snake_case のまま読む
// (https://docs.asterisk.org/Latest_API/API_Documentation/Asterisk_REST_Interface/)

public sealed record CallerId(string Name = "", string Number = "");

/// <summary>dialplan のいまの場所。FAX を聞き分けた Asterisk は exten を fax にして Stasis から出す</summary>
public sealed record Dialplan(string Context = "", string Exten = "");

public sealed record Channel(string Id, string Name = "", string State = "", CallerId? Caller = null, Dialplan? Dialplan = null);

public sealed record Bridge(string Id);

public sealed record Recording(string Name, string State = "", [property: JsonPropertyName("target_uri")] string TargetUri = "");

/// <summary>
/// WebSocket で届くイベント。type で中身が変わるので、段階 1 で使う項目を 1 つの型にまとめて読む (使わない項目は null)。
/// StasisStart・StasisEnd・ChannelDestroyed・RecordingFinished・RecordingFailed を使う
/// </summary>
public sealed record AriEvent(
    string Type,
    Channel? Channel = null,
    IReadOnlyList<string>? Args = null,
    Recording? Recording = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AriEvent))]
[JsonSerializable(typeof(Channel))]
[JsonSerializable(typeof(Bridge))]
public sealed partial class AriJson : JsonSerializerContext
{
    public static AriEvent? Event(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, Default.AriEvent);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
