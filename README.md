# WinBlip

iMessage on Windows, through your own Mac. Published by [TrustKeeper](https://trustkeeper.org).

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

## Install and connect

Run the WinBlip MSI for your PC (x64 or ARM64), then open **WinBlip** from Start.
The installer includes the Windows runtimes and Fred Nix's Blip bridge. Setup uses the
Windows OpenSSH Client optional feature to create a key. The Mac needs working Python 3
with SQLite (run `xcode-select --install` in Terminal if needed).

1. On first launch, enter the Mac's address, short account name and SSH port. You can
   reopen the wizard from **... > Set up a Mac**. Use **Settings** for a custom SSH key.
2. Compare the fingerprint with the output of the Terminal command shown in the wizard.
   Only trust a match. If the dedicated key already works, setup skips installation.
3. Enter your Mac login password to install the bridge and restrict the dedicated key.
   The wizard uses it for that SSH login only. It leaves an existing bridge in place.
4. Follow the Full Disk Access instructions below and select **Check access**. Choose
   **Finish** to save the connection. Be at the Mac to approve the first send.

Cancelling before Finish leaves the saved connection unchanged. Files or keys already
installed remain in place. Uninstalling WinBlip from Windows leaves user data and Mac
setup intact. To revoke this PC, remove its matching public key line from
`~/.ssh/authorized_keys` on the Mac. Keep the bridge if other devices use it.

**... > About WinBlip** shows the installed version, architecture, original project and license.

## Command-line setup

As an alternative, run the PowerShell script from this repository (requires Git or
`-BlipSource` pointing at a Blip checkout):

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

## Build the Windows installers

On Windows with the .NET 10 SDK, run from the repository root:

```powershell
.\scripts\build-installer.ps1
.\scripts\build-installer.ps1 -Architecture arm64
```

The script installs WiX 5.0.2 locally, publishes a self-contained build, and writes
`publish\WinBlip-<version>-<architecture>.msi` plus WiX debugging symbols.
The MSI installs for all users, adds a Start menu shortcut and supports upgrades and
removal through Installed apps. Increment `Version` in `src/WinBlip/WinBlip.csproj`
for a new release. These local builds are unsigned.

## What it does

- Conversation list with contact names and photos, unread dots, and a filter box (Ctrl+K). Pinned
  conversations sit above the list as a grid of large round photos, as in Messages on the Mac.
- Drag the divider to resize the conversation list, or focus it and use the arrow keys. Double-click
  to reset its width. Click the arrow beside Messages or press Ctrl+B to collapse the list into a
  narrow strip with Show conversations, New message and More. The window resizes from the left
  to keep the conversation in place. Ctrl+K reopens the list for search. WinBlip remembers the
  width and collapsed state between launches.
- Right-click a conversation: Pin / Unpin, Mark as Read / Mark as Unread, Hide Alerts / Show Alerts.
  Manual read and unread actions sync with the Mac for direct and group conversations. Pinning and
  alerts change the Mac for one-to-one conversations only. WinBlip verifies read status and retries
  temporary failures on refresh. A delayed read stops at the last message you saw.
- Hide Conversation, in the same menu, takes a conversation out of the list on this PC only, groups
  included. Nothing is deleted and the Mac is not told. It comes back by itself with its next message,
  sent or received; until then a search still finds it (marked with a crossed-out eye), where you can
  open it or choose Unhide Conversation.
- Threads with bubbles for iMessage / SMS / RCS, group sender labels, photos (HEIC arrives as JPEG),
  file attachments, link cards, replies, tapbacks, edited and unsent markers, "Read" and "Delivered".
- Play audio messages in the thread. Use the slider to seek. The waveform comes from decoded
  audio. Small clips load when the row appears, larger ones when you press Play. Playback stops
  when you leave the thread. Unsupported formats and recordings over 64 MiB of decoded audio
  offer an external player. Right-click to open or save the original.
- Sticker overlays follow the bubble as it resizes. Sticker reactions appear beside tapbacks.
  Stickers without usable placement appear below the message. Try the Theo Marchetti thread
  in demo mode for a short synth recording, a star sticker and a web link.
- For links without a Messages card, choose **Load link preview** or enable **Settings > Privacy >
  Automatically preview web links**. Loading contacts the site and possibly its image host from
  your PC, exposing your IP address. Automatic fetching starts off. WinBlip previews up to three
  additional public HTTP(S) links per message and keeps these cards in memory for 20 minutes.
- Right-click a message: a tapback strip, Reply, Quote and reply, Copy (or Copy selection); on a
  photo Open, Copy image and Save as; on a link Open link and Copy link.
- Sending text and files: Enter sends, Shift+Enter is a new line; paste an image, drop a file, or use
  the paperclip. A send that fails stays in the thread with Retry.
- Press Enter in the sidebar filter to search message history. Ctrl+F searches the open conversation
  with an option to search all conversations. Choose a match and select **Open conversation** to
  jump to it. Search returns up to 100 results. The transcript loads up to 4,000 messages.
- Unsent text stays in memory as you switch conversations. Closing the app completely or changing
  connections clears it. Staged files and reply targets are cleared when you switch chats.
- Click the smiley beside the composer to browse emoji by category or search by name or shortcode.
  Choosing an emoji replaces the selection or inserts at the caret. Recent choices last for the session.
- New conversation (Ctrl+N) by name, number or email, looked up in Contacts on the Mac.
- Open Contacts from the Messages menu (Ctrl+Shift+C) or New Message. Search the in-memory directory by name, nickname, organization, phone or email, or browse the 50 most recently changed contacts. Use the contact icon in a conversation to see the sender or group participants. Choose a phone number or email to start a draft.
- Create a contact in the Mac's default account, inspect account counts, or review up to 200 distinct addresses from recent conversations for duplicates and shared numbers. The review leaves all cards unchanged.
- Use **Review Mac cards** with a phone number or email to select a specific card, inspect its fields, copy or save a vCard, or open it in Contacts on the Mac. Exported cards may include private notes and photos. Editing, merging and deleting are handled on the Mac. Shared city lookup uses existing Find My sharing only when requested.
- In demo mode, try Maya's two cards. New demo contacts last for the current session.
- New messages arrive by push (the bridge watches the Messages database), with a slow poll as a
  safety net. Toast notifications with a reply box; closing the window keeps WinBlip in the tray.
- Click a security code notification to copy the code without leaving the app you're using.
  Choose **Open chat** to read the conversation instead. WinBlip recognizes codes in direct
  messages for five minutes. After that or after a restart, clicking opens the chat.
- Settings has sections for Connection, Notifications, Privacy, Messages and Storage. Under
  **Messages**, enable tapbacks, inline replies, Undo Send or marking a conversation read on the Mac
  when you open it here. These options start off. Right-click your own plain text iMessage in a
  direct conversation within two minutes of sending to use **Undo Send**.

Opening a conversation clears its dot on this PC only. Nothing is marked read on the Mac, and no read
receipt goes out, unless you turn that on or choose Mark as Read from the menu.

Tapbacks, replies, Undo Send, pinning, alerts and marking unread work by driving the Messages window on the Mac,
so each takes a second or two, briefly brings Messages forward there, and needs one more permission:
**Accessibility** for `/usr/libexec/sshd-keygen-wrapper` (Privacy & Security > Accessibility). They
also need the Mac's screen unlocked. The change shows here at once and is put back, with a note under
the list, if the Mac refuses it.

FaceTime links, incoming typing indicators, saving contacts and starting a new group are
still pending. Older Mac installations may need a bridge upgrade for search or Undo Send.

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
- **On disk.** `%APPDATA%\WinBlip\settings.json`; `%LOCALAPPDATA%\WinBlip` holds read marks, hidden conversations, window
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

Sending, Undo Send, tapbacks, replies, mark-read, pinning and alerts need Messages.app and are only exercised
against the fake.

For a picture of the window without a screen, set `WINBLIP_SNAPSHOT` to a `.png` path before starting:
the app renders its own content to that file a few seconds after launch, and again whenever the file
is deleted.

## Credits

WinBlip © 2026 TrustKeeper, released under the [MIT license](LICENSE). The license ships as
LICENSE.txt next to the app and appears in About.

The bridge, its protocol and the design it implies are [Blip](https://github.com/nixfred/blip) by
Fred Nix (MIT). WinBlip bundles the non-test files from Blip's
[bridge/mac at 2ae6c35](https://github.com/nixfred/blip/tree/2ae6c353b3a541e4c8bad5ea298deb3418efe677/bridge/mac)
under [third_party/blip](third_party/blip), with the [original MIT notice](third_party/blip/LICENSE).
The notice also ships as Blip-LICENSE.txt and appears in About. The command-line setup
script can fetch a separate checkout.

The emoji catalog and searchable aliases come from Blip's Unicode Emoji 18.0 and iamcal/emoji-data
tables. See [Unicode License v3](third_party/blip/UNICODE-LICENSE.txt) and the
[emoji-data MIT notice](third_party/blip/EMOJI-DATA-LICENSE.txt). Glyph support depends on the Windows font.

Inline audio uses NAudio and Concentus. Web previews use Html Agility Pack.
The [media library notices](third_party/Media-LICENSES.txt) ship with WinBlip.
