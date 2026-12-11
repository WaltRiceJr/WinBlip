# WinBlip

iMessage on Windows, through your own Mac.

WinBlip is a native Windows front end for the Mac-side bridge of [Blip](https://github.com/nixfred/blip).
Your Mac stays signed in to Messages; WinBlip talks to a handful of small tools on it over SSH. No
cloud relay, no account, nothing on the Mac but Blip's scripts.

![WinBlip showing demo conversations](docs/screenshot.png)

## What you need

- A Mac that is signed in to Messages and stays awake, with **Remote Login** on
  (System Settings > General > Sharing).
- A way for the PC to reach it: the same network, or Tailscale.
- Windows 10 2004 or later (built and run on Windows 11), x64 or ARM64.
- To build: the .NET 10 SDK. Nothing else; the Windows App SDK comes in as a NuGet package.

## Setup

One script pairs the PC with the Mac:

```powershell
.\scripts\setup-mac.ps1 -MacHost my-mac -User me
```

It creates a key just for WinBlip (`%USERPROFILE%\.ssh\blip_ed25519`), and if that key does not work
yet, logs in to the Mac with your password (ssh asks twice; the script never sees it) to:

- install Blip's bridge tools into `~/.blip/bin`, unless a bridge is already there (it is left alone;
  `-UpgradeBridge` replaces it);
- add the key to `~/.ssh/authorized_keys` as
  `restrict,command="$HOME/.blip/bin/blip-dispatch"`, after backing the file up to
  `authorized_keys.before-winblip`.

That key can run Blip's tools and nothing else: no shell, no file copy, no port forwarding. The script
then checks the key, checks that ssh may read the Messages database, and writes
`%APPDATA%\WinBlip\settings.json`. It is safe to run again.

Two macOS permissions cannot be scripted. If you already use Blip from another machine they are
already granted.

1. **Full Disk Access** for `/usr/libexec/sshd-keygen-wrapper` (Privacy & Security > Full Disk Access,
   `+`, Cmd+Shift+G). Without it ssh cannot read Messages; the script tells you if this is missing.
2. **Automation > Messages**: the first send makes the Mac ask whether `sshd-keygen-wrapper` may
   control Messages. Click Allow, on the Mac, within two minutes. `setup-mac.ps1 -Check` triggers the
   same question on demand.

You can also skip the script and fill in the Mac's address, your user name and a key in
**... > Settings**, if the bridge and key are already in place.

## Run

```powershell
dotnet run --project src\WinBlip                 # from source
dotnet run --project src\WinBlip -- --demo       # invented conversations, no Mac needed, nothing is sent

dotnet publish src\WinBlip -c Release -r win-x64 --self-contained -o publish\WinBlip
publish\WinBlip\WinBlip.exe                      # a folder you can copy anywhere and pin
```

## What it does

- Conversation list with contact names and photos, unread dots, and a filter box (Ctrl+K). Pinned
  conversations sit above the list as a grid of large round photos, as in Messages on the Mac.
- Right-click a conversation: Pin / Unpin, Mark as Read / Mark as Unread, Hide Alerts / Show Alerts.
  Pinning, alerts and marking unread change the Mac too, so they follow you to every device. The
  bridge can do this for one-to-one conversations only; for a group those items are greyed out.
- Threads with bubbles for iMessage / SMS / RCS, group sender labels, photos (HEIC arrives as JPEG),
  file attachments, link cards, replies, tapbacks, edited and unsent markers, "Read" and "Delivered".
- Right-click a message: a tapback strip, Reply, Quote and reply, Copy (or Copy selection); on a
  photo Open, Copy image and Save as; on a link Open link and Copy link.
- Sending text and files: Enter sends, Shift+Enter is a new line; paste an image, drop a file, or use
  the paperclip. A send that fails stays in the thread with Retry.
- New conversation (Ctrl+N) by name, number or email, looked up in Contacts on the Mac.
- New messages arrive by push (the bridge watches the Messages database), with a slow poll as a
  safety net. Toast notifications with a reply box; closing the window keeps WinBlip in the tray.
- Optional, off by default, in Settings: sending tapbacks and inline replies, and marking a
  conversation read on the Mac when you open it here. While tapbacks or replies are off, the message
  menu offers a shortcut to turn them on.

Opening a conversation clears its dot on this PC only. Nothing is marked read on the Mac, and no read
receipt goes out, unless you turn that on or choose Mark as Read from the menu.

Tapbacks, replies, pinning, alerts and marking unread work by driving the Messages window on the Mac,
so each takes a second or two, briefly brings Messages forward there, and needs one more permission:
**Accessibility** for `/usr/libexec/sshd-keygen-wrapper` (Privacy & Security > Accessibility). They
also need the Mac's screen unlocked. The change shows here at once and is put back, with a note under
the list, if the Mac refuses it.

Not here yet, though the bridge supports them: unsend, FaceTime links, typing indicators, saving
contacts, full-text search of message history, starting a new group.

## How it is put together

```
src/WinBlip.Core    no UI: wire models, transports, the bridge client, conversation/thread layout,
                    the session (connect, refresh, push, backoff), the media cache, settings
src/WinBlip         WinUI 3 app (Windows App SDK, unpackaged): window, message rows, dialogs,
                    tray icon, toasts
tests               xunit; see below
scripts             setup-mac.ps1, make-icons.py
```

- **Transport.** By default one SSH connection is held open in-process (SSH.NET) and every query,
  byte stream and the push channel share it; Windows' own `ssh.exe` has no connection multiplexing, so
  a process per call would mean a handshake per call. Settings can switch to `ssh.exe` anyway.
- **Protocol.** Blip's, unchanged: tools named on the SSH command line with POSIX-quoted arguments,
  JSON on stdout, message bodies and file bytes on stdin (never in arguments), `imsg serve` for a
  persistent read channel and `imsg watch` for change pings.
- **Host key.** Trusted on first connect, stored in settings, and a change afterwards is refused with
  an explanation (Settings has "Forget").
- **On disk.** `%APPDATA%\WinBlip\settings.json`; `%LOCALAPPDATA%\WinBlip` holds read marks, window
  size, the avatar and attachment cache (clearable in Settings) and `errors.log`. No message text is
  stored. Downloaded attachments carry the Mark of the Web and only known-safe types open directly.

## Tests

```powershell
dotnet test                                      # model, layout, session and client against a fake bridge
.\tests\real-bridge.ps1                          # the same client against Blip's real Mac tools
```

`real-bridge.ps1` needs WSL with python3. Blip's tools are Python over SQLite, so everything except
the parts that drive Messages.app runs on Linux: the script builds an invented `chat.db`, and the tests
run the real `blip-dispatch`, `imsg`, `contacts` against it. With `WINBLIP_TEST_SSH` set,
`SshTransportTests` also run the built-in transport over a real SSH connection to
`tests/fixtures/fake_sshd.py`, which fronts those same tools.

Sending, tapbacks, replies, mark-read, pinning and alerts need Messages.app and are only exercised
against the fake.

For a picture of the window without a screen, set `WINBLIP_SNAPSHOT` to a `.png` path before starting:
the app renders its own content to that file a few seconds after launch, and again whenever the file
is deleted.

## Credits

The bridge, its protocol and the design it implies are [Blip](https://github.com/nixfred/blip) by
Fred Nix (MIT). WinBlip contains none of Blip's code; the setup script fetches the bridge from Blip's
repository and installs it on your Mac.
