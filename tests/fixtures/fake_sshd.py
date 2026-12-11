#!/usr/bin/env python3
"""A stand-in for the Mac's sshd, for testing WinBlip's SSH transport end to end.

    pip install asyncssh
    python fake_sshd.py --key <client.pub> --bridge <wsl path of bridge/mac> [--home /tmp/winblip-it] [--port 2222]

It accepts exactly one public key and treats it the way Blip's setup enrols the real
one: `restrict,command="blip-dispatch"`. Every exec request is handed to the REAL
blip-dispatch (run under WSL with HOME pointed at the fixture) in SSH_ORIGINAL_COMMAND,
with stdin, stdout, stderr and the exit status passed straight through. So the client
is exercised over the real SSH protocol against the real tools; only Messages.app is
missing. Listens on 127.0.0.1 only.
"""
import argparse
import asyncio
import sys

import asyncssh


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--key", required=True, help="the one client public key to accept")
    ap.add_argument("--bridge", required=True, help="WSL path of Blip's bridge/mac directory")
    ap.add_argument("--home", default="/tmp/winblip-it")
    ap.add_argument("--distro", default="Ubuntu")
    ap.add_argument("--port", type=int, default=2222)
    args = ap.parse_args()

    async def handle(process: asyncssh.SSHServerProcess) -> None:
        pipe = asyncio.subprocess.PIPE
        proc = await asyncio.create_subprocess_exec(
            "wsl.exe", "-d", args.distro, "-e", "env", f"HOME={args.home}",
            f"SSH_ORIGINAL_COMMAND={process.command or ''}", "python3", f"{args.bridge}/blip-dispatch",
            stdin=pipe, stdout=pipe, stderr=pipe)

        async def up() -> None:                      # client → tool, EOF included
            try:
                while data := await process.stdin.read(65536):
                    proc.stdin.write(data)
                    await proc.stdin.drain()
            except (asyncssh.Error, OSError):
                pass
            finally:
                try:
                    proc.stdin.close()
                except OSError:
                    pass

        async def down(src: asyncio.StreamReader, dst) -> None:   # tool → client
            while data := await src.read(65536):
                dst.write(data)
                await dst.drain()

        async def hangup() -> None:                  # the client closing is how a watcher is stopped
            await process.wait_closed()
            if proc.returncode is None:
                proc.kill()

        side = [asyncio.create_task(up()), asyncio.create_task(hangup())]
        try:
            await asyncio.gather(down(proc.stdout, process.stdout), down(proc.stderr, process.stderr))
            process.exit(await proc.wait())
        except (asyncssh.Error, OSError):
            pass
        finally:
            for t in side:
                t.cancel()
            if proc.returncode is None:
                proc.kill()

    async def serve() -> None:
        await asyncssh.create_server(
            asyncssh.SSHServer, "127.0.0.1", args.port,
            server_host_keys=[asyncssh.generate_private_key("ssh-ed25519")],
            authorized_client_keys=args.key, process_factory=handle, encoding=None)
        print(f"listening on 127.0.0.1:{args.port}", flush=True)
        await asyncio.Event().wait()

    try:
        asyncio.run(serve())
    except KeyboardInterrupt:
        sys.exit(0)


if __name__ == "__main__":
    main()
