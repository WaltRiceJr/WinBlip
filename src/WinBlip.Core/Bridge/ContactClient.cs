using System.Text;
using System.Text.Json;
using WinBlip.Core.Model;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Bridge;

public sealed record ContactSource(string Name, int Records, string? Error);
public sealed record ContactCard(string Token, int AccountNumber, string SourceName, bool HasPhoto, int MatchCount);
public sealed record ContactCandidate(string Name, ContactCard[] Cards);
public sealed record ContactMatch(string Handle, ContactCandidate[] Candidates);
public sealed record ContactField(string Key, string Label, string Value);
public sealed record ContactAudit(int HandleCount, int NoMatchCount, ContactMatch[] Duplicates, ContactMatch[] Conflicts);
public sealed record SharedCity(string? City, DateTimeOffset? ObservedAt, DateTimeOffset? ExpiresAt);

public sealed class ContactClient(ITransport transport)
{
    // Unlike imsg, the Contacts helpers use camelCase. Requests with personal data travel on stdin.
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public Task<WireContact[]> DirectoryAsync(CancellationToken ct) =>
        RunAsync<WireContact[]>("dump", null, ct);
    public Task<ContactSource[]> SourcesAsync(CancellationToken ct) =>
        RunAsync<ContactSource[]>("sources", null, ct);
    public Task<ContactMatch> MatchesAsync(string handle, CancellationToken ct) =>
        RunAsync<ContactMatch>("resolve", new { operation = "candidates", handle }, ct);
    public Task<SharedCity> CityAsync(string handle, CancellationToken ct) =>
        RunAsync<SharedCity>("shared-city", new { handle }, ct);

    public Task<ContactAudit> AuditAsync(string[] handles, CancellationToken ct)
    {
        if (handles.Length is < 1 or > 200) throw new ArgumentException("Select between 1 and 200 addresses.");
        return RunAsync<ContactAudit>("resolve", new { operation = "audit", handles }, ct, 300);
    }

    private sealed record Detail(string Handle, string Token, ContactField[]? Fields, string? Vcard);
    private async Task<Detail> ExactAsync(string operation, string handle, string token, CancellationToken ct)
    {
        var result = await RunAsync<Detail>("resolve", new { operation, handle, token }, ct).ConfigureAwait(false);
        if (result.Token != token || result.Handle != handle) throw new InvalidDataException("The selected card changed. Refresh Contacts.");
        return result;
    }

    public async Task<ContactField[]> FieldsAsync(string handle, string token, CancellationToken ct) =>
        (await ExactAsync("details", handle, token, ct).ConfigureAwait(false)).Fields
            ?? throw new InvalidDataException("No fields returned.");

    public async Task<byte[]> VCardAsync(string handle, string token, CancellationToken ct)
    {
        var data = (await ExactAsync("vcard", handle, token, ct).ConfigureAwait(false)).Vcard;
        if (string.IsNullOrEmpty(data) || data.Length > 3 * 1024 * 1024) throw new InvalidDataException("Invalid vCard size.");
        var bytes = Convert.FromBase64String(data);
        var text = Encoding.UTF8.GetString(bytes).Trim().TrimStart('\uFEFF');
        if (!text.StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase) ||
            !text.EndsWith("END:VCARD", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid vCard.");
        return bytes;
    }

    public async Task OpenAsync(string handle, string token, CancellationToken ct)
    {
        var result = await RunAsync<JsonElement>("resolve", new { operation = "open", handle, token }, ct).ConfigureAwait(false);
        if (!Flag(result, "opened")) throw new InvalidDataException("The Mac could not open the card.");
    }

    public async Task CreateAsync(ContactDraft draft, CancellationToken ct)
    {
        draft.Validate();
        var result = await RunAsync<JsonElement>("create", new { operation = "create", confirmed = true, draft.Handle,
            draft.FirstName, draft.LastName, draft.Phone, draft.Email }, ct, 90).ConfigureAwait(false);
        if (!Flag(result, "created")) throw new InvalidDataException("Save unconfirmed. Check Contacts on the Mac before retrying.");
    }

    private static bool Flag(JsonElement value, string name) =>
        value.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;

    private async Task<T> RunAsync<T>(string command, object? request, CancellationToken ct, int seconds = 45)
    {
        var create = command == "create";
        byte[] stdin = request is null ? [] : JsonSerializer.SerializeToUtf8Bytes(request, Options);
        if (stdin.Length > (create ? 8192 : 48 * 1024)) throw new ArgumentException("Contact request is too large.");
        var result = await transport.ExecAsync(create ? "contact-save" : "contacts", create ? [] : ["--json", command],
            stdin, TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
        const string unavailable = "Contacts unavailable. Check the Mac bridge and Contacts permissions.";
        try
        {
            if (request is not null)
            {
                using var doc = JsonDocument.Parse(result.Stdout);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException(unavailable);
                if (!result.Ok || !Flag(root, "ok"))
                {
                    string? code = root.TryGetProperty("code", out var reason) ? reason.GetString() : null;
                    throw new BridgeToolException(code switch
                    {
                        "duplicate" => "That phone number or email is already in Contacts. Review the existing card.",
                        "permission" => "Allow the bridge to access Contacts on the Mac.",
                        "busy" => "The Mac is saving another contact. Try again shortly.",
                        "invalid" => "Check the name, phone number and email.",
                        "unknown" => "Save unconfirmed. Check Contacts on the Mac before retrying.",
                        _ => root.TryGetProperty("error", out var error) ? error.GetString() ?? unavailable : unavailable
                    }, result.ExitCode);
                }
            }
            if (!result.Ok) throw new BridgeToolException(unavailable, result.ExitCode);
            return JsonSerializer.Deserialize<T>(result.Stdout, Options) ?? throw new InvalidDataException(unavailable);
        }
        catch (JsonException) { throw new BridgeToolException(unavailable, result.ExitCode); }
    }
}
