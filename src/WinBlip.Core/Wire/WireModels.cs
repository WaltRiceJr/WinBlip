using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinBlip.Core.Wire;

// The JSON the Mac bridge tools print. Field names are the bridge's (snake_case);
// everything optional is nullable because older bridges omit newer fields.

public sealed class WireMessage
{
    /// <summary>chat.db message ROWID: stable identity across polls.</summary>
    public long Id { get; set; }
    public string? Guid { get; set; }
    /// <summary>UTC ISO-8601 to the second ("2026-09-07T18:33:12Z"); lexical order is chronological.</summary>
    public string Ts { get; set; } = "";
    public string? ActivityTs { get; set; }
    public bool FromMe { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Service { get; set; }
    public string? Chat { get; set; }
    public string? Text { get; set; }
    public bool? Read { get; set; }
    public bool? Tapback { get; set; }
    public int? Error { get; set; }
    public bool? Scheduled { get; set; }
    public string? ReadAt { get; set; }
    public bool? Delivered { get; set; }
    public List<WireTapback>? Tapbacks { get; set; }
    public List<WireAttachment>? Attachments { get; set; }
    public List<WireStickerOverlay>? Stickers { get; set; }
    public WireReplyTo? ReplyTo { get; set; }
    public bool? Edited { get; set; }
    public bool? Retracted { get; set; }
    public string? Effect { get; set; }
    public bool? Audio { get; set; }
    public WireLink? Link { get; set; }
    public bool? StickerOrphan { get; set; }
}

public sealed class WireTapback
{
    public string Emoji { get; set; } = "";
    public bool FromMe { get; set; }
    public string? By { get; set; }
    public string? Kind { get; set; }
}

public sealed class WireAttachment
{
    /// <summary>Attachment ROWID as a string (64-bit safe). Empty for a sticker with no file.</summary>
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Mime { get; set; }
    public long? Bytes { get; set; }
    public JsonElement? Sticker { get; set; }

    [JsonIgnore] public bool IsSticker => Sticker is { ValueKind: JsonValueKind.Object };
    [JsonIgnore] public bool IsImage => (Mime ?? "").StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsVideo => (Mime ?? "").StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsAudio => (Mime ?? "").StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
}

public sealed class WireStickerOverlay
{
    public WireAttachment? Attachment { get; set; }
    public string? Guid { get; set; }
    public int Part { get; set; }
    public bool Reaction { get; set; }
    public StickerPlacement? Placement { get; set; }

    // Some bridge versions include the transform only inside attachment.sticker.
    [JsonIgnore]
    public StickerPlacement? EffectivePlacement
    {
        get
        {
            if (Placement is { Valid: true }) return Placement;
            if (Attachment?.Sticker is not { ValueKind: JsonValueKind.Object } sticker ||
                !sticker.TryGetProperty("placement", out var value) || value.ValueKind != JsonValueKind.Object) return null;
            try { return value.Deserialize<StickerPlacement>(WireJson.Options) is { Valid: true } p ? p : null; }
            catch (JsonException) { return null; }
        }
    }
    public bool FromMe { get; set; }
    public string? By { get; set; }
}

public sealed record StickerPlacement(double X, double Y, double Scale, double Rotation)
{
    [JsonIgnore] public bool Valid => X is >= -3 and <= 3 && Y is >= -3 and <= 3 && Scale is >= 0.1 and <= 4
        && Math.Abs(Rotation) <= Math.Tau;

    public (double Left, double Top, double Size, double Degrees) Fit(double width, double height)
    {
        // The axis-aligned bounding box grows when a square sticker is rotated.
        var factor = Math.Abs(Math.Cos(Rotation)) + Math.Abs(Math.Sin(Rotation));
        var size = Math.Min(Math.Clamp(40 * Scale, 24, 120), Math.Min(width, height) / factor);
        var radius = Math.Min(size * factor, Math.Min(width, height)) / 2;
        return (Math.Clamp(X * width, radius, width - radius) - size / 2,
                Math.Clamp(Y * height, radius, height - radius) - size / 2, size, Rotation * 180 / Math.PI);
    }
}

public sealed class WireReplyTo
{
    public string? Text { get; set; }
    public bool FromMe { get; set; }
    public WireAttachment? Attachment { get; set; }
}

public sealed class WireLink
{
    public string? Url { get; set; }
    public string? Title { get; set; }
    public string? Summary { get; set; }
    public string? ImageId { get; set; }
}

/// <summary>One row of <c>imsg --json chats</c>: a conversation with preview and pin metadata.</summary>
public sealed class WireChat
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Service { get; set; }
    public int Messages { get; set; }
    public string? Last { get; set; }
    public string? LastText { get; set; }
    public bool LastFromMe { get; set; }
    public string? LastHandle { get; set; }
    public string? LastName { get; set; }
    public WireLastAttachment? LastAttachment { get; set; }
    public bool Pinned { get; set; }
    public int? PinOrder { get; set; }
    public string? PinName { get; set; }
    public bool Muted { get; set; }
    public List<string>? Aliases { get; set; }
}

public sealed class WireLastAttachment
{
    public string? Name { get; set; }
    public string? Mime { get; set; }
    public bool? Sticker { get; set; }
}

/// <summary>One row of <c>imsg --json groups</c>.</summary>
public sealed class WireGroup
{
    public string Chat { get; set; } = "";
    /// <summary>The AppleScript chat GUID a send to this group needs (<c>imsg-send --chat-id</c>).</summary>
    public string? Guid { get; set; }
    public string? Name { get; set; }
    public List<string>? Participants { get; set; }
    public Dictionary<string, string?>? ParticipantNames { get; set; }
    public Dictionary<string, string?>? ParticipantShortNames { get; set; }
}

public sealed class WireReadState
{
    public int Version { get; set; }
    public List<WireReadChat> Chats { get; set; } = [];
}

public sealed class WireReadChat
{
    public string Chat { get; set; } = "";
    public int Unread { get; set; }
    public string? Oldest { get; set; }
    public string? Latest { get; set; }
    public List<string>? Aliases { get; set; }
}

public sealed class WireContact
{
    public string? Name { get; set; }
    public string? Org { get; set; }
    public string? First { get; set; }
    public string? Last { get; set; }
    public string? Nick { get; set; }
    public string? Title { get; set; }
    public double? Modified { get; set; }
    public List<WirePhone>? Phones { get; set; }
    public List<WireEmail>? Emails { get; set; }
}

public sealed class WirePhone
{
    public string? Number { get; set; }
    public string? Label { get; set; }
}

public sealed class WireEmail
{
    public string? Address { get; set; }
    public string? Label { get; set; }
}

public static class WireJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static T Parse<T>(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<T>(utf8, Options) ?? throw new JsonException("bridge returned null");
}
