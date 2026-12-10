# macOS optimized host

This fork of Sunshine makes a Mac a better streaming host: 1440p at 120 fps on Apple silicon, lower and steadier
latency and correct colors. Everything else is upstream Sunshine.

## What changed

| Change | Effect |
|--------|--------|
| [`vt_frames_in_flight`](configuration.md#vt_frames_in_flight) (1-3) | VideoToolbox may encode the next frame while the previous one is still in the encoder, and each packet is sent as soon as its frame is done. With 2, an M2 Pro streams 2560x1440 HEVC at 120 fps (and an M4 sustains 144 fps); with 1 it tops out around 87-113 fps. |
| [`vt_low_latency_rc`](configuration.md#vt_low_latency_rc), now opt-in | VideoToolbox's low-latency rate control roughly halves the Apple silicon encoder's throughput at high resolutions. Standard rate control (still realtime, no frame reordering) is now the default. |
| Batched UDP sends via `sendmsg_x` | `platf::send_batch()` on macOS now sends up to 64 UDP packets in a single `sendmsg_x` syscall (stack-allocated, zero heap allocations per batch) instead of falling back to 40-150 individual `sendmsg` calls per frame. |
| `mach_wait_until` pacing timer & critical video thread QoS | Replaces `std::this_thread::sleep_for` in `macos_high_precision_timer` with `mach_wait_until` plus a 100 us final yield spin, and elevates `video::encode` and `stream::videoBroadcast` to `QOS_CLASS_USER_INTERACTIVE`. |
| User-interactive ScreenCaptureKit queue & `os_unfair_lock` | Delivers ScreenCaptureKit frames on a dedicated `QOS_CLASS_USER_INTERACTIVE` serial queue instead of the default-priority queue, and replaces `@synchronized(self)` on the hot frame-latch path with `os_unfair_lock`. |
| Zero-copy VideoToolbox capture & early IOSurface release | Skips `CVPixelBufferLockBaseAddress` on the native VideoToolbox path (CPU never reads pixel data), pre-reserves the Annex-B output vector, releases captured IOSurfaces before Annex-B conversion, and requests `MaximizePowerEfficiency = false`. |
| Color range and matrix from the client | Capture in the range (full or limited) and matrix (Rec. 601 or 709) the client asked for, rendered to sRGB. Moonlight 6.2 asks for full range; before, it got limited range and washed-out blacks. |
| Latency-critical activity while streaming | A host with no visible window (a LaunchAgent, a headless Mac) is no longer put under App Nap or timer coalescing during a stream. |
| VideoToolbox property log, `MaxFrameDelayCount = 0` | A debug log shows exactly how each encoder session was configured. |
| Privacy indicator kept out of the capture | Cherry-picked from upstream: the purple screen-recording dot does not appear in the stream. |
| `scripts/build-install.sh` | Builds, signs with an identity you name, and installs `Sunshine.app`. |

### Measured

Mac mini M2 Pro (headless, 2560x1440 virtual display), Moonlight-qt 6.2 on a Windows PC over gigabit Ethernet,
HEVC 8-bit at 100 Mbps, 120 fps requested, frame-rate test page in a browser:

| Settings | Stream frame rate | Host processing latency (avg) |
|----------|-------------------|-------------------------------|
| `vt_frames_in_flight = 2`, standard rate control | 120.1 fps | 11.8 ms |
| `vt_frames_in_flight = 1`, standard rate control | about 87 fps (encoder test) | 14.0 ms (at 60 fps content) |
| `vt_frames_in_flight = 1`, low-latency rate control (upstream behavior) | 79.7 fps | 16.8 ms |

## Install

Requirements: macOS 15 or newer on Apple silicon, the build dependencies from [Building](building.md#macos)
(Homebrew: `boost cmake miniupnpc ninja node openssl@3 opus pkg-config qtbase qtsvg`).
If the link step fails with an undefined `_ASN1_STRING_get_length`, build against OpenSSL 4:
`brew install openssl@4` and run the script with `OPENSSL_FORMULA=openssl@4`.

1. Pick a code-signing identity and keep using it. macOS ties Screen Recording, Accessibility and the other
   permissions to the signature, so a build signed with the same identity keeps them, and a different one has to be
   granted again. A self-signed "Code Signing" certificate made in Keychain Access (Certificate Assistant > Create a
   Certificate) works. List identities with `security find-identity -p codesigning`.
2. Build and install to `/Applications`:

   ```sh
   git clone --recurse-submodules <this repository> sunshine && cd sunshine
   scripts/build-install.sh -s <SHA-1 of your identity>     # or -s - for an ad hoc signature
   ```

   The script never picks an identity on its own. `-l <LaunchAgent label>` restarts your LaunchAgent after
   installing; `--help` lists the other options.
3. Start Sunshine (open the app, or run it from a LaunchAgent), open the Web UI at `https://localhost:47990`, create
   the login, and grant the permissions macOS asks for (see [Getting started](getting_started.md#macos)).
4. Set the encoder options, either in the Web UI (**Configuration > VideoToolbox Encoder**) or in `sunshine.conf`:

   ```
   encoder = videotoolbox
   vt_frames_in_flight = 2
   ```

   `vt_low_latency_rc` already defaults to `disabled`.
5. Pair Moonlight as usual and set it to your display's resolution and refresh rate.

### Headless Macs and virtual displays: avoid HiDPI

On a Mac without a monitor, stream a virtual display set to the client's resolution and refresh rate, for example
2560x1440 at 120 Hz. Use a **1x (non-HiDPI)** mode. With a HiDPI ("Retina") virtual display, ScreenCaptureKit
delivers at most 60 frames per second, whatever the display's refresh rate, so the stream cannot go above 60 fps.
Check the mode in **System Settings > Displays**: the resolution list should show the plain 2560x1440 entry, not one
marked as scaled or HiDPI.

### Running it as a LaunchAgent

Give the LaunchAgent `ProcessType = Interactive`. Without it, launchd applies background resource limits (CPU and
timer throttling) to the job, which adds latency to capture and input. Also disable App Nap if the Mac has no monitor:
`defaults write NSGlobalDomain NSAppSleepDisabled -bool YES`.

```xml
<key>ProgramArguments</key>
<array>
  <string>/Applications/Sunshine.app/Contents/MacOS/Sunshine</string>
  <string>/Users/you/.config/sunshine/sunshine.conf</string>
</array>
<key>RunAtLoad</key><true/>
<key>KeepAlive</key><true/>
<key>ProcessType</key><string>Interactive</string>
```
