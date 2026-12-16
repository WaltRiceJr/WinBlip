using System.IO.Compression;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using WinBlip.Core.Model;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Bridge;

/// <summary>
/// A stand-in for the Mac that speaks the bridge tools' wire format, for trying the app
/// without one (<c>WinBlip.exe --demo</c>) and for the tests. Every person is invented and
/// every number is in the 555-01xx range reserved for fiction. Sends are simulated:
/// nothing leaves this process.
/// </summary>
public sealed class DemoTransport : ITransport
{
    private readonly object _gate = new();
    private readonly List<WireMessage> _messages = [];
    private readonly Dictionary<string, Person> _people = new();
    private readonly List<WireGroup> _groups = [];
    private readonly List<string> _pins = [];
    private readonly HashSet<string> _muted = [];
    private readonly List<Pipe> _watchers = [];
    private long _nextId = 1000;

    /// <summary>Every imsg-send this transport received: (argv, stdin). The tests read it.</summary>
    public List<(string[] Args, byte[] Stdin)> Sent { get; } = [];
    public bool Offline { get; set; }
    public bool AutoReply { get; set; } = true;

    private sealed record Person(string Handle, string Name, uint Color, bool Photo);

    public DemoTransport()
    {
        Add("+15555550101", "Maya Okafor", 0xFF5B8DEF, true);
        Add("+15555550102", "Jonas Lindqvist", 0xFF34A853, true);
        Add("+15555550103", "Priya Raman", 0xFFE8710A, true);
        Add("+15555550104", "Dad", 0xFF8E63CE, false);
        Add("theo@example.com", "Theo Marchetti", 0xFFD93F6B, true);
        Add("+15555550106", "Ines Carvalho", 0xFF129EAF, false);
        Add("+15555550107", "", 0xFF777777, false);                 // not in Contacts
        Add("+15555550108", "Sam Whitlock", 0xFFB06000, true);

        _groups.Add(Group("chat100000000000000001", "iMessage;+;chat100000000000000001", "Trailheads", "+15555550101", "+15555550102", "+15555550103"));
        _groups.Add(Group("chat100000000000000002", "iMessage;+;chat100000000000000002", "", "+15555550104", "+15555550106"));
        _pins.AddRange(["+15555550101", "chat100000000000000001"]);
        _muted.Add("chat100000000000000002");

        var now = DateTime.UtcNow;
        DateTime At(double minutesAgo) => now.AddMinutes(-minutesAgo);

        // Maya: a lively DM with a photo, a tapback, a reply and receipts.
        In("+15555550101", At(60 * 26), "Are you still up for the ridge loop Saturday?");
        Out("+15555550101", At(60 * 26 - 2), "Yes! I checked the forecast, clear until about 3");
        Out("+15555550101", At(60 * 26 - 3), "I can drive if you bring coffee ☕");
        In("+15555550101", At(60 * 25), "Deal", tapbacks: [new WireTapback { Emoji = "❤️", FromMe = true }]);
        In("+15555550101", At(190), "Look what the trail crew put up", attachments: [Photo("7001", "IMG_4410.HEIC", "image/heic")]);
        Out("+15555550101", At(186), "That is a serious bridge", tapbacks: [new WireTapback { Emoji = "😂", By = "Maya Okafor" }]);
        In("+15555550101", At(185), "They named it after the dog");
        In("+15555550101", At(184), "🐕");
        Out("+15555550101", At(42), "Leaving at 7:30. Does that still work?", delivered: true, readAt: At(40));
        In("+15555550101", At(6), "7:30 works. Bringing the good thermos", reply: new WireReplyTo { Text = "Leaving at 7:30. Does that still work?", FromMe = true }, read: false);
        In("+15555550101", At(5), "Also this is the route https://example.com/trails/ridge-loop", read: false,
            link: new WireLink { Url = "https://example.com/trails/ridge-loop", Title = "Ridge Loop: 9.4 miles, 2,100 ft", Summary = "A full-day loop with two creek crossings.", ImageId = "7002" });

        // Trailheads: a named group.
        In("chat100000000000000001", At(60 * 30), "Who has the group permit?", from: "+15555550102");
        In("chat100000000000000001", At(60 * 30 - 4), "Me. Printed two copies", from: "+15555550103");
        Out("chat100000000000000001", At(60 * 30 - 6), "Legend");
        In("chat100000000000000001", At(75), "Reminder: microspikes. The north side is still icy", from: "+15555550103",
            tapbacks: [new WireTapback { Emoji = "👍", FromMe = true }, new WireTapback { Emoji = "👍", By = "Jonas" }]);
        In("chat100000000000000001", At(70), "Packed. Also bringing the big first aid kit", from: "+15555550102");
        In("chat100000000000000001", At(12), "Carpool from my place?", from: "+15555550101", read: false);

        // Jonas: delivered, then a failed send.
        In("+15555550102", At(60 * 5), "Did the invoice go out?");
        Out("+15555550102", At(60 * 5 - 9), "Sent this morning. I will forward the confirmation", delivered: true);
        In("+15555550102", At(60 * 4), "Perfect, thanks", edited: true);

        // Priya: a PDF and a long message.
        In("+15555550103", At(60 * 9), "Draft itinerary attached. Tell me what I got wrong.", attachments: [new WireAttachment { Id = "7003", Name = "Itinerary v3.pdf", Mime = "application/pdf", Bytes = 184_320 }]);
        Out("+15555550103", At(60 * 8), "Reading now. Day two looks ambitious: the pass adds at least ninety minutes if the snow bridge is out, and the last ferry is at 6:10, so I would swap days two and three and keep the long drive for the morning we are fresh.", delivered: true, readAt: At(60 * 7.5));
        In("+15555550103", At(60 * 7), "Good catch. Swapping.");

        // Dad: SMS (green).
        In("+15555550104", At(60 * 50), "Call when you get a minute", service: "SMS");
        Out("+15555550104", At(60 * 49), "Will do, after dinner", service: "SMS");
        In("+15555550104", At(60 * 20), "Your mother found the photo albums", service: "SMS");

        In("theo@example.com", At(60 * 72), "The synth arrived. It is enormous.");
        Out("theo@example.com", At(60 * 71), "Send a recording when it is plugged in", delivered: true);
        In("theo@example.com", At(60 * 70 + 2), "https://example.com/");
        In("theo@example.com", At(60 * 70 + 1), "", attachments:
            [new WireAttachment { Id = "7004", Name = "Synth.wav", Mime = "audio/wav", Bytes = 192044 }]);
        _messages[^1].Audio = true;
        _messages[^1].Stickers = [new WireStickerOverlay
        {
            Guid = "demo-star", By = "Theo", Placement = new(0.88, 0.22, 1, -0.22),
            Attachment = new WireAttachment { Id = "7005", Name = "Star.png", Mime = "image/png",
                Sticker = JsonSerializer.SerializeToElement(new { label = "Star" }) }
        }];
        In("theo@example.com", At(60 * 70), "🎹🎶");

        In("chat100000000000000002", At(60 * 96), "Sunday lunch at ours?", from: "+15555550104", service: "SMS");
        In("chat100000000000000002", At(60 * 95), "We will bring dessert", from: "+15555550106", service: "SMS");

        In("+15555550107", At(60 * 120), "Your package is out for delivery today.", service: "SMS");
        In("+15555550108", At(60 * 200), "Great seeing you last week");
        Out("+15555550108", At(60 * 199), "Likewise. Let us not leave it a year this time", error: 22);
    }

    private void Add(string handle, string name, uint color, bool photo) => _people[handle] = new Person(handle, name, color, photo);

    private WireGroup Group(string chat, string guid, string name, params string[] members) => new()
    {
        Chat = chat, Guid = guid, Name = name, Participants = [.. members],
        ParticipantNames = members.ToDictionary(m => m, m => (string?)NameOf(m)),
        ParticipantShortNames = members.ToDictionary(m => m, m => (string?)TextUtil.FirstName(NameOf(m))),
    };

    private string NameOf(string handle) => _people.TryGetValue(handle, out var p) && p.Name.Length > 0 ? p.Name : handle;
    private string? ContactName(string? handle) => handle is not null && _people.TryGetValue(handle, out var p) && p.Name.Length > 0 ? p.Name : null;

    private static WireAttachment Photo(string id, string name, string mime) => new() { Id = id, Name = name, Mime = mime, Bytes = 2_400_000 };

    private void In(string chat, DateTime at, string text, string? from = null, string service = "iMessage", bool read = true,
        List<WireTapback>? tapbacks = null, List<WireAttachment>? attachments = null, WireReplyTo? reply = null, WireLink? link = null, bool edited = false)
    {
        var handle = from ?? chat;
        _messages.Add(new WireMessage
        {
            Id = _nextId++, Guid = Guid.NewGuid().ToString().ToUpperInvariant(), Ts = TextUtil.FormatTs(at), FromMe = false, Handle = handle,
            Name = ContactName(handle), Service = service, Chat = chat, Text = text, Read = read, Tapback = false, Error = 0,
            Tapbacks = tapbacks, Attachments = attachments, ReplyTo = reply, Link = link, Edited = edited ? true : null,
        });
    }

    private void Out(string chat, DateTime at, string text, string service = "iMessage", bool delivered = false, DateTime? readAt = null,
        List<WireTapback>? tapbacks = null, int error = 0)
    {
        _messages.Add(new WireMessage
        {
            Id = _nextId++, Guid = Guid.NewGuid().ToString().ToUpperInvariant(), Ts = TextUtil.FormatTs(at), FromMe = true, Handle = null,
            Name = TextUtil.IsGroupId(chat) ? null : ContactName(chat), Service = service, Chat = chat, Text = text, Read = true, Tapback = false,
            Error = error, Delivered = delivered || readAt is not null ? true : null, ReadAt = readAt is { } r ? TextUtil.FormatTs(r) : null, Tapbacks = tapbacks,
        });
    }

    // ---------------------------------------------------------------- ITransport

    public Task ConnectAsync(CancellationToken ct)
    {
        if (Offline) throw new BridgeOfflineException("Cannot reach demo-mac (the demo is set offline).");
        return Task.CompletedTask;
    }

    public async Task<ExecResult> ExecAsync(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin = default,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (Offline) throw new BridgeOfflineException("Cannot reach demo-mac (the demo is set offline).");
        await Task.Delay(tool == "imsg-send" ? 450 : tool == "imsg-read" ? 500 : 15, ct).ConfigureAwait(false);     // a believable round trip
        lock (_gate)
        {
            return tool switch
            {
                "ping" => Text("pong\n"),
                "imsg" when args.Contains("search") => Json(_messages.AsEnumerable().Reverse()
                    .Where(m => (Value(args, "--chat") is not { } chat || m.Chat == chat)
                        && m.Text?.Contains(Encoding.UTF8.GetString(stdin.Span), StringComparison.OrdinalIgnoreCase) == true)
                    .Take(100).Select(Plain).ToList()),
                "imsg" => Imsg(args),
                "imsg-unsend" => Unsend(args),
                "imsg-send" => Send(args, stdin.ToArray()),
                "imsg-read" => Read(args),
                "imsg-react" => React(args),
                "imsg-reply" => Reply(args, stdin.ToArray()),
                "contacts" => Contacts(args),
                _ => new ExecResult(64, [], $"blip-dispatch: '{tool}' is not a Blip tool\n"),
            };
        }
    }

    public async Task<ExecResult> ExecToStreamAsync(string tool, IReadOnlyList<string> args, Stream destination,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var r = await ExecAsync(tool, args, default, timeout, ct).ConfigureAwait(false);
        await destination.WriteAsync(r.Stdout, ct).ConfigureAwait(false);
        return r with { Stdout = [] };
    }

    public Task<IStreamSession> OpenStreamAsync(string tool, IReadOnlyList<string> args, CancellationToken ct = default)
    {
        if (Offline) throw new BridgeOfflineException("Cannot reach demo-mac (the demo is set offline).");
        if (tool != "imsg" || !args.Contains("watch"))
            throw new NotSupportedException("the demo has no serve channel");        // exercises the one-shot fallback
        var pipe = new Pipe();
        lock (_gate) _watchers.Add(pipe);
        pipe.Writer.AsStream().Write("ready\n"u8);
        return Task.FromResult<IStreamSession>(new DemoSession(this, pipe));
    }

    /// <summary>Someone writes in, as if they had just sent it.</summary>
    public void Receive(string chat, string text)
    {
        lock (_gate) In(chat, DateTime.UtcNow, text, read: false);
        Tick();
    }

    private void Tick()
    {
        Pipe[] watchers;
        lock (_gate) watchers = [.. _watchers];
        var line = Encoding.ASCII.GetBytes($"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}\n");
        foreach (var w in watchers)
        {
            try { w.Writer.AsStream().Write(line); } catch (InvalidOperationException) { }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class DemoSession(DemoTransport owner, Pipe pipe) : IStreamSession
    {
        public Stream Input { get; } = new MemoryStream();
        public Stream Output { get; } = pipe.Reader.AsStream();

        public ValueTask DisposeAsync()
        {
            lock (owner._gate) owner._watchers.Remove(pipe);
            pipe.Writer.Complete();
            return ValueTask.CompletedTask;
        }
    }

    // ---------------------------------------------------------------- the tools

    private static ExecResult Text(string s) => new(0, Encoding.UTF8.GetBytes(s), "");
    private static ExecResult Json<T>(T value) => new(0, JsonSerializer.SerializeToUtf8Bytes(value, WireJson.Options), "");
    private static ExecResult Fail(int code, string error) => new(code, [], error + "\n");

    private static string? Value(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++) if (args[i] == flag) return args[i + 1];
        return null;
    }

    private ExecResult Imsg(IReadOnlyList<string> args)
    {
        var chatArg = Value(args, "--chat");
        var positional = args.Where(a => !a.StartsWith('-') && a != chatArg).ToList();
        var sub = positional.FirstOrDefault() ?? "";
        switch (sub)
        {
            case "chats": return Json(Chats());
            case "groups": return Json(_groups);
            case "read-state": return Json(ReadState());
            case "recent":
            {
                var n = positional.Count > 1 && int.TryParse(positional[1], out var v) ? v : 20;
                return Json(_messages.OrderByDescending(m => m.Ts, StringComparer.Ordinal).ThenByDescending(m => m.Id).Take(n).Select(Plain).ToList());
            }
            case "thread":
            {
                var n = positional.Count > 1 && int.TryParse(positional[1], out var v) ? v : 50;
                var rows = _messages.Where(m => m.Chat == chatArg).OrderBy(m => m.Ts, StringComparer.Ordinal).ThenBy(m => m.Id).ToList();
                return Json(rows.Skip(Math.Max(0, rows.Count - n)).ToList());
            }
            case "avatar":
            {
                if (chatArg is not null) return Fail(1, "");
                var handle = args[^1];
                if (!_people.TryGetValue(handle, out var p) || !p.Photo) return Fail(1, "");
                return new ExecResult(0, Png.Portrait(160, p.Color, TextUtil.Initials(p.Name)), "");
            }
            case "attachment":
            {
                var id = positional.Count > 1 ? positional[1] : "";
                return id switch
                {
                    "7001" => new ExecResult(0, Png.Landscape(960, 720, 0xFF4F86C6, 0xFF2E5D34), ""),
                    "7002" => new ExecResult(0, Png.Landscape(600, 314, 0xFFE9A15B, 0xFF5B4636), ""),
                    "7004" => new ExecResult(0, Synth(), ""),
                    "7005" => new ExecResult(0, Png.Star(), ""),
                    "7003" => Text("%PDF-1.4\n% demo itinerary\n"),
                    _ => Fail(1, "error: no such visible attachment"),
                };
            }
            case "session": return Text("{\"version\":1,\"gui\":true}");
            default: return Fail(64, $"imsg: unknown command '{sub}'");
        }
    }

    /// <summary>The plain rows <c>recent</c> prints: no --rich extras.</summary>
    private static WireMessage Plain(WireMessage m) => new()
    {
        Id = m.Id, Ts = m.Ts, FromMe = m.FromMe, Handle = m.Handle, Name = m.Name, Service = m.Service, Chat = m.Chat,
        Text = m.Text, Read = m.Read, Tapback = m.Tapback, Error = m.Error, Edited = m.Edited, Retracted = m.Retracted,
    };

    private List<WireChat> Chats()
    {
        var list = new List<WireChat>();
        foreach (var g in _messages.GroupBy(m => m.Chat!))
        {
            var last = g.OrderBy(m => m.Ts, StringComparer.Ordinal).ThenBy(m => m.Id).Last();
            var group = _groups.FirstOrDefault(x => x.Chat == g.Key);
            var pin = _pins.IndexOf(g.Key);
            var attachment = last.Attachments?.FirstOrDefault();
            list.Add(new WireChat
            {
                Id = g.Key,
                Name = string.IsNullOrEmpty(group?.Name) ? null : group!.Name,
                Service = last.Service,
                Messages = g.Count(),
                Last = last.Ts,
                LastText = last.Text,
                LastFromMe = last.FromMe,
                LastHandle = last.Handle ?? "",
                LastName = last.FromMe ? (group is null ? ContactName(g.Key) : null) : ContactName(last.Handle),
                LastAttachment = attachment is null ? null : new WireLastAttachment { Name = attachment.Name, Mime = attachment.Mime },
                Pinned = pin >= 0,
                PinOrder = pin >= 0 ? pin : null,
                PinName = pin >= 0 && group is null ? TextUtil.FirstName(NameOf(g.Key)) : null,
                Muted = _muted.Contains(g.Key),
                Aliases = [],
            });
        }
        return [.. list.OrderByDescending(c => c.Last, StringComparer.Ordinal)];
    }

    private WireReadState ReadState()
    {
        var state = new WireReadState { Version = 1 };
        foreach (var g in _messages.Where(m => !m.FromMe).GroupBy(m => m.Chat!))
        {
            var inbound = g.OrderByDescending(m => m.Ts, StringComparer.Ordinal).ThenByDescending(m => m.Id).ToList();
            var trailing = inbound.TakeWhile(m => m.Read == false).ToList();
            state.Chats.Add(new WireReadChat
            {
                Chat = g.Key, Unread = trailing.Count, Latest = inbound[0].Ts,
                Oldest = trailing.Count > 0 ? trailing[^1].Ts : null, Aliases = [],
            });
        }
        return state;
    }

    private ExecResult Send(IReadOnlyList<string> args, byte[] stdin)
    {
        Sent.Add(([.. args], stdin));
        if (!args.Contains("--yes")) return Fail(1, "dry run");
        var guid = Value(args, "--chat-id");
        var chat = guid is not null ? _groups.FirstOrDefault(g => g.Guid == guid)?.Chat : Value(args, "--to");
        if (string.IsNullOrEmpty(chat)) return Fail(1, "error: pass one of --to <handle>, --chat-id <guid>, or --self");
        var service = Value(args, "--service") ?? "iMessage";

        var text = "";
        List<WireAttachment>? attachments = null;
        if (args.Contains("--file-stdin"))
        {
            var expected = int.Parse(Value(args, "--file-bytes") ?? "0");
            var cap = int.Parse(Value(args, "--text-stdin-bytes") ?? "0");
            if (stdin.Length - cap != expected) return Fail(1, $"error: short file on stdin ({stdin.Length - cap} of {expected} bytes) — not sent");
            text = Encoding.UTF8.GetString(stdin, 0, cap);
            var name = Value(args, "--name") ?? "file";
            attachments = [new WireAttachment { Id = "", Name = name, Mime = "application/octet-stream", Bytes = expected }];
        }
        else
        {
            text = Encoding.UTF8.GetString(stdin);
            if (text.Trim().Length == 0) return Fail(1, "error: empty message text");
        }

        Out(chat, DateTime.UtcNow, text, service, delivered: service != "SMS");
        if (attachments is not null) _messages[^1].Attachments = attachments;
        _ = Task.Run(async () =>
        {
            await Task.Delay(200).ConfigureAwait(false);
            Tick();
            if (!AutoReply || TextUtil.IsGroupId(chat) || chat != "+15555550101") return;
            await Task.Delay(2600).ConfigureAwait(false);
            lock (_gate) In(chat, DateTime.UtcNow, "Ha, noted. See you Saturday 🙌", read: false);
            Tick();
        });
        return Text("sent\n");
    }

    private ExecResult Unsend(IReadOnlyList<string> args)
    {
        var message = _messages.FirstOrDefault(m => m.Guid == Value(args, "--guid"));
        if (!args.Contains("--yes") || message is not { FromMe: true, Service: "iMessage" }
            || TextUtil.IsGroupId(message.Chat) || message.Attachments?.Count > 0
            || TextUtil.ParseTs(message.Ts) is not { } sent || DateTime.UtcNow - sent.ToUniversalTime() >= TimeSpan.FromMinutes(2))
            return Fail(64, "This message cannot be withdrawn.");
        message.Retracted = true;
        message.Text = "";
        Tick();
        return Text("ok");
    }

    private ExecResult Read(IReadOnlyList<string> args)
    {
        var chat = Value(args, "--chat");
        if (args.Count == 2 && args[0] is "--pin" or "--unpin" or "--mute" or "--unmute" or "--unread")
        {
            // Only unread supports groups among these actions.
            var handle = args[1];
            if ((args[0] != "--unread" && TextUtil.IsGroupId(handle)) || !_messages.Any(m => m.Chat == handle))
                return Fail(1, $"imsg-read: no one-to-one conversation with {handle}");
            switch (args[0])
            {
                case "--pin": if (!_pins.Contains(handle)) _pins.Add(handle); break;
                case "--unpin": _pins.Remove(handle); break;
                case "--mute": _muted.Add(handle); break;
                case "--unmute": _muted.Remove(handle); break;
                default:
                    if (_messages.LastOrDefault(m => m.Chat == handle && !m.FromMe) is { } newest) newest.Read = false;
                    break;
            }
            _ = Task.Run(async () => { await Task.Delay(150).ConfigureAwait(false); Tick(); });
            return Text("ok\n");
        }
        if (Value(args, "--through") is { } through && _messages.Any(m => m.Chat == chat && !m.FromMe && string.CompareOrdinal(m.Ts, through) > 0))
            return Fail(75, "A newer message arrived.");
        foreach (var m in _messages.Where(m => !m.FromMe && (args.Contains("--all") || m.Chat == chat))) m.Read = true;
        _ = Task.Run(async () => { await Task.Delay(150).ConfigureAwait(false); Tick(); });
        return Text("ok\n");
    }

    private static readonly Dictionary<string, string> TapbackEmoji = new()
    {
        ["love"] = "❤️", ["like"] = "👍", ["dislike"] = "👎", ["laugh"] = "😂", ["emphasize"] = "‼️", ["question"] = "❓",
    };

    private ExecResult React(IReadOnlyList<string> args)
    {
        var guid = Value(args, "--guid");
        var target = _messages.FirstOrDefault(m => m.Guid == guid);
        var kind = args.FirstOrDefault(a => TapbackEmoji.ContainsKey(a));
        if (target is null || kind is null) return Fail(1, "imsg-react: no such message");
        target.Tapbacks ??= [];
        target.Tapbacks.RemoveAll(t => t.FromMe);
        if (!args.Contains("--remove")) target.Tapbacks.Add(new WireTapback { Emoji = TapbackEmoji[kind], FromMe = true });
        _ = Task.Run(async () => { await Task.Delay(150).ConfigureAwait(false); Tick(); });
        return Text("ok\n");
    }

    private ExecResult Reply(IReadOnlyList<string> args, byte[] stdin)
    {
        var target = _messages.FirstOrDefault(m => m.Guid == Value(args, "--guid"));
        if (target is null) return Fail(1, "imsg-reply: no such message");
        Out(target.Chat!, DateTime.UtcNow, Encoding.UTF8.GetString(stdin), target.Service ?? "iMessage", delivered: true);
        _messages[^1].ReplyTo = new WireReplyTo { Text = target.Text, FromMe = target.FromMe };
        _ = Task.Run(async () => { await Task.Delay(150).ConfigureAwait(false); Tick(); });
        return Text("ok\n");
    }

    private ExecResult Contacts(IReadOnlyList<string> args)
    {
        var positional = args.Where(a => !a.StartsWith('-')).ToList();
        var query = positional.Count > 1 ? positional[1] : "";
        var hits = _people.Values.Where(p => p.Name.Length > 0 && (p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || p.Handle.Contains(query)))
            .Select(p => new WireContact
            {
                Name = p.Name,
                Phones = p.Handle.Contains('@') ? [] : [new WirePhone { Number = p.Handle, Label = "mobile" }],
                Emails = p.Handle.Contains('@') ? [new WireEmail { Address = p.Handle }] : [],
            }).ToList();
        return Json(hits);
    }

    // ---------------------------------------------------------------- invented pictures

    private static byte[] Synth()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        const int rate = 16000, samples = rate * 6;
        writer.Write("RIFF"u8); writer.Write(36 + samples * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(samples * 2);
        double[] notes = [261.63, 329.63, 392, 493.88, 440, 392, 329.63, 293.66];
        for (int i = 0; i < samples; i++)
        {
            double t = (double)i / rate, phase = t % 0.75;
            double tone = Math.Sin(Math.Tau * notes[(int)(t / 0.75)] * phase);
            writer.Write((short)(7000 * tone * Math.Min(1, phase * 60) * Math.Exp(-5 * phase)));
        }
        return buffer.ToArray();
    }

    private static class Png
    {
        public static byte[] Landscape(int w, int h, uint sky, uint ground)
        {
            var px = new byte[w * h * 3];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    // Two ridgelines against a graded sky: enough to read as a photograph.
                    var ridge1 = h * 0.55 + Math.Sin(x / (double)w * 7.0) * h * 0.08 + Math.Sin(x / (double)w * 23.0) * h * 0.02;
                    var ridge2 = h * 0.70 + Math.Sin(x / (double)w * 4.0 + 1.3) * h * 0.06;
                    uint c;
                    if (y > ridge2) c = Shade(ground, 0.75 + 0.25 * (y - ridge2) / (h - ridge2));
                    else if (y > ridge1) c = Shade(Mix(ground, sky, 0.45), 0.9);
                    else c = Mix(sky, 0xFFFFFFFF, 0.55 * y / ridge1);
                    var i = (y * w + x) * 3;
                    px[i] = (byte)(c >> 16); px[i + 1] = (byte)(c >> 8); px[i + 2] = (byte)c;
                }
            }
            return Encode(w, h, px);
        }

        public static byte[] Portrait(int size, uint color, string initials)
        {
            var px = new byte[size * size * 3];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    // A head-and-shoulders silhouette on the person's colour.
                    var dx = x - size / 2.0;
                    var head = dx * dx + Math.Pow(y - size * 0.40, 2) < Math.Pow(size * 0.19, 2);
                    var body = dx * dx / Math.Pow(size * 0.36, 2) + Math.Pow(y - size * 1.02, 2) / Math.Pow(size * 0.40, 2) < 1;
                    var c = head || body ? Mix(color, 0xFFFFFFFF, 0.72) : Shade(color, 1.0 - 0.18 * y / size);
                    var i = (y * size + x) * 3;
                    px[i] = (byte)(c >> 16); px[i + 1] = (byte)(c >> 8); px[i + 2] = (byte)c;
                }
            }
            return Encode(size, size, px);
        }

        private static uint Mix(uint a, uint b, double t)
        {
            static uint Ch(uint a, uint b, int shift, double t) =>
                (uint)Math.Clamp(((a >> shift) & 0xFF) * (1 - t) + ((b >> shift) & 0xFF) * t, 0, 255) << shift;
            return 0xFF000000 | Ch(a, b, 16, t) | Ch(a, b, 8, t) | Ch(a, b, 0, t);
        }

        private static uint Shade(uint c, double f) => Mix(0xFF000000, c, Math.Clamp(f, 0, 1));

        public static byte[] Star()
        {
            var pixels = new byte[128 * 128 * 4];
            for (int i = 0; i < 128 * 128; i++)
            {
                double x = i % 128 - 64, y = i / 128 - 64;
                double radius = 45 + 15 * Math.Cos(5 * Math.Atan2(x, -y));
                double edge = Math.Sqrt(x * x + y * y) - radius;
                if (edge > 3) continue;
                pixels[i * 4] = 255;
                pixels[i * 4 + 1] = (byte)(edge > 0 ? 255 : 187 - y / 2);
                pixels[i * 4 + 2] = (byte)(edge > 0 ? 255 : 30);
                pixels[i * 4 + 3] = 255;
            }
            return Encode(128, 128, pixels, 4);
        }

        private static byte[] Encode(int w, int h, byte[] rgb, int channels = 3)
        {
            using var raw = new MemoryStream();
            using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            {
                for (var y = 0; y < h; y++)
                {
                    z.WriteByte(0);                              // filter: none
                    z.Write(rgb, y * w * channels, w * channels);
                }
            }
            using var png = new MemoryStream();
            png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            var ihdr = new byte[13];
            WriteBe(ihdr, 0, (uint)w); WriteBe(ihdr, 4, (uint)h);
            ihdr[8] = 8; ihdr[9] = (byte)(channels == 4 ? 6 : 2);                            // 8-bit RGB
            Chunk(png, "IHDR", ihdr);
            Chunk(png, "IDAT", raw.ToArray());
            Chunk(png, "IEND", []);
            return png.ToArray();
        }

        private static void WriteBe(byte[] b, int at, uint v)
        {
            b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v;
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4];
            WriteBe(len, 0, (uint)data.Length);
            s.Write(len);
            var typed = new byte[4 + data.Length];
            Encoding.ASCII.GetBytes(type, typed);
            data.CopyTo(typed, 4);
            s.Write(typed);
            var crc = new byte[4];
            WriteBe(crc, 0, Crc(typed));
            s.Write(crc);
        }

        private static readonly uint[] Table = [.. Enumerable.Range(0, 256).Select(n =>
        {
            var c = (uint)n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            return c;
        })];

        private static uint Crc(byte[] data)
        {
            var c = 0xFFFFFFFF;
            foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFF;
        }
    }
}
