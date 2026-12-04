# Sunshine clipboard companion (Windows)

Adds clipboard sharing to Moonlight on Windows: while a Moonlight stream to a Sunshine host with clipboard sharing
is open, text, images, HTML and RTF copied on either side can be pasted on the other.

It needs no configuration. It reads the client certificate, private key and pinned host certificates that Moonlight
stored when you paired it, finds the host from Moonlight's stream window, and connects to the host's GameStream HTTPS
port with that identity. See [docs/clipboard.md](../../docs/clipboard.md) for the design and the protocol.

## Use

- Install: run `SunshineClipboard.exe` (per user, no administrator rights; copies itself to
  `%LOCALAPPDATA%\SunshineClipboard` and starts at logon, hidden).
- Remove: `SunshineClipboard.exe --uninstall`.
- Scripts and SSH: add `--quiet` to either command to suppress the message box.
- Log: `%LOCALAPPDATA%\SunshineClipboard\clipboard.log` (sizes and timings only, never clipboard contents).
- Optional `%LOCALAPPDATA%\SunshineClipboard\config.json`, re-read when it changes:
  `{"push_on_connect": true, "max_bytes": 33554432, "formats": {"text": true, "image": true, "html": true, "rtf": true}}`.

Diagnostics: `--hosts <out.json>` writes the paired hosts and addresses found in Moonlight's settings (no keys or
certificates). `--probe <out.json> [host:port]` opens the clipboard channel to every paired host (or to the given
address), pings it and writes what the host answered, for example `HTTP 409` when no stream is running; it does not
touch the clipboard. `--dump <out.json>`, `--set-text <file>`, `--set-html <file>` and `--set-image <png>` read or set the clipboard; run them in
the desktop session (for example from a one-shot scheduled task), not over SSH.

## Build

With the .NET 8 SDK or newer, on any OS:

```sh
./build.sh                    # out/SunshineClipboard.exe (about 0.2 MB), needs the .NET 8 Desktop Runtime
./build.sh --self-contained   # out/SunshineClipboard.exe (about 65 MB), no runtime needed
```
