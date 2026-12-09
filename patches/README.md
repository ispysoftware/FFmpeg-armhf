# FFmpeg source patches

Applied to the extracted FFmpeg source with `patch -p1`, in filename order, by
both the Dockerfile (Linux/Windows targets) and `build_macos.sh`. Keep the two
apply steps in sync. Files must stay LF (`.gitattributes` pins `*.patch`), and
both apply steps strip CRLF defensively anyway.

## 0001-rtsp-accept-unlabeled-tcp-interleaved-reply.patch

Some cheap OEM camera firmwares (sricam clones and similar) reply to a TCP
SETUP request with a Transport header that omits the explicit lower-transport
token but still carries the interleaved channel parameter:

    Transport: RTP/AVP;unicast;interleaved=0-1

Per RFC 2326 the lower transport defaults to UDP, so stock ffmpeg parses this
as a UDP reply and fails the handshake with "Nonmatching transport in server
reply", even though the reply is functionally a valid TCP-interleaved answer
(VLC and other RTSP clients accept it). The patch makes `rtsp_parse_transport`
treat an RTP reply with an `interleaved=` parameter and no explicit lower
transport as TCP — `interleaved` is only meaningful on TCP, so this cannot
misclassify a genuine UDP reply.

Verify after each FFmpeg version bump that the hunks still apply. Both apply
steps use `-N` (never reverse-apply a patch that looks already applied - macOS's
`patch` otherwise answers its own "Assume -R? [y]" prompt and removes the change)
and fail the build unless the patch applies cleanly and a reverse dry run shows
it fully in place.

## 0003-d3d12va-share-command-queues.patch

NVIDIA's Windows driver (seen on 32.0.16.2124, RTX 5080) caps the D3D12 video
command queues one process may create: about 50 `VIDEO_DECODE` queues, about 64
decode + `VIDEO_PROCESS` together, with `COPY` queues taking a little of the same
budget. Creating one more doesn't fail the call - it removes the device
(`DXGI_ERROR_DEVICE_REMOVED`, reason `DXGI_ERROR_DRIVER_INTERNAL_ERROR`), so
every D3D12 decoder and filter in the process dies at once. Reproduced with
plain D3D12 calls, no FFmpeg. AMD showed no limit up to 200 of each.

Stock FFmpeg creates a queue per decoder (`VIDEO_DECODE`), per frames context
(`COPY`, for downloads) and per `scale_d3d12` instance (`VIDEO_PROCESS`), so a
process hit the cap at ~47 decoders, or ~31 with GPU scaling.

The patch adds `avpriv_d3d12va_get_command_queue()` to libavutil: decode,
process and copy queues come from a round-robin pool of 8 per type, shared by
every device context on the same `ID3D12Device` (D3D12CreateDevice returns one
device per adapter per process, so separately created device contexts share
too). Queues are free-threaded; each user keeps its own command lists,
allocators and fences. A pool is released with the last device context using
its device, so a removed device isn't kept alive. The three call sites
(`d3d12va_decode.c`, `hwcontext_d3d12va.c` helper objects, `vf_scale_d3d12.c`)
take their queue from it. Not upstream (yet).

## 0004-swresample-x86-no-red-zone-on-win64.patch

`libswresample/x86/resample.asm` (`resample_common_*` and `resample_linear_*`,
every int16 / float / double variant) keeps its context pointer at `[rsp-0x8]`
and its source pointer at `[rsp-0x10]`: "use red-zone for variable storage".
That is fine on unix64. Windows x64 has no red zone, so anything the kernel
delivers to the thread mid-call overwrites those slots: a special user-mode
APC (`QueueUserAPC2`) does, when the stack happens to sit at the one depth in
four where the kernel's frame reaches `[rsp-0x10]`. Shadow stacks on or off
makes no difference to that.

The function then returns a garbage "samples consumed" count, swresample adds
it to `in_buffer_index` and subtracts it from `in_buffer_count`, and the next
pass reads far outside the buffer: `swr_convert` returns `AVERROR(EINVAL)` or
the process dies with an access violation in swresample. Found from a crash
dump on 2026-12-07 (index -416,071,819, count 416,074,805, and the overwritten
slot holding the thread's shadow stack pointer). That crash happened in Agent
under the Visual Studio debugger as a recording closed. What delivered the
interrupt is not known: forced GCs alone did not reproduce it in 60 runs, so
it may need a debugger.

The patch makes the win64 build use the shadow space of the first two
arguments (`[rstk + stack_offset + 8]` and `+ 16`), which the callee owns.
unix64 and x86-32 are untouched, so this changes nothing on Linux or macOS.

Tested with `0004-repro/swr_redzone.c`, which interrupts a resampling thread
with special APCs at four stack depths: stock 9.1 failed in 12 of 12 runs
(`AVERROR(EINVAL)`, 0xC0000005 or 0xC0000409); a 9.1 `swresample-7.dll` with
the same change made in the binary failed in 0 of 12, with identical output.
The first patched build (Build Windows run 47776974875, 2026-12-07, gpl and
lgpl) passed too: 0 of 24 runs failed, shadow stacks on and off, and all 18
functions address the shadow space. Run the repro again after an FFmpeg
version bump. `resample.asm` is identical in 9.1
and master (2026-11-21), so it applies to both; 9.0 has a different file.
Reported upstream on 2026-12-07 with the patch and the repro:
https://code.ffmpeg.org/FFmpeg/FFmpeg/issues/26670. Drop this patch once a
release carries the fix.

Agent briefly carried a workaround too (32 bit internal samples on Windows,
which has no assembly and so avoids this code). It was removed on 2026-12-07
once the patched builds were published: it covered Agent's own resamplers
only, not FFmpeg's internal ones (the Opus decoder resamples SILK frames with
swresample), so this patch is the fix. A GPL `ffmpeg9.1` folder downloaded
before that date still holds the unpatched DLLs.

## 0005-libvpxenc-apply-bit-rate-changed-after-init.patch

`libavcodec/libvpxenc.c` reads `avctx->bit_rate` once, in `vpx_init`. A rate
written to the codec context afterwards never reaches libvpx: the only thing
`vpx_encode` passes on per frame is a changed `qmax`. libx264, NVENC and QSV
all take a changed `bit_rate` on a running encoder, so VP8 and VP9 were the
only WebRTC encoders in Agent that could not follow its congestion controller.
Agent raised `qmax` instead, which only helps a picture that is already at
`qmax`. On a link capped at 96 kbps a still scene kept sending about 170 kbps
and the viewer got no picture until the cap was lifted (Pi, 2026-12-08).

The patch remembers the `bit_rate` the encoder was last given and, in
`vpx_encode`, passes a changed one to libvpx with `vpx_codec_enc_config_set`
before the frame is encoded - the call the `qmax` block above it already makes.
Only the target changes (`rc_target_bitrate`, and `ss_target_bitrate[0]` for
VP9, as at init): the buffer sizes are in milliseconds, so they follow it, and
the rate-control mode stays what it was at open. It does nothing with temporal
layers (their rates are set per layer) or in two-pass. The applied rate is
remembered rather than compared with libvpx's config because VP9 clamps the
target it stores, which would mean a reconfigure on every frame. If libvpx
refuses the rate, the error is logged and encoding carries on at the old rate.

**The patch is not enough for VP8 on its own: the encoder must be opened in
CBR** (`rc_min_rate == rc_max_rate == bit_rate`, which makes the wrapper pick
`VPX_CBR`). In one-pass VBR libvpx VP8 keeps a 60 second budget, and while the
stream is inside it the quantiser is held at its running average
(`calc_pframe_target_size` in `vp8/encoder/ratectrl.c`, the `ni_av_qi` branch),
so a new target is ignored until the surplus is spent. VP9 has no such hold.

Measured with `0005-repro` (libvpx 1.17.0 in the 9.1 LGPL Windows build,
1920x1080 at 10 fps, Agent's encoder settings, synthetic scenes, rate cut at
60 s and restored later; kbps before the cut / 0-10 s after it / once settled):

| VP8 scene, cut | VBR, qmax only (stock) | VBR + target | CBR + target |
|---|---|---|---|
| still, 6000 to 96 | 433 / 567 / 550 | 418 / 454 / 114 after 120 s | 436 / 112 / 109 |
| slow motion, 6000 to 200 | 728 / 806 / 800 | 744 / 764 / 203 after 160 s | 738 / 199 / 195 |
| busy, 6000 to 1000 | 6007 / 6038 / 6030 | 6008 / 6663 / 1017 after 40 s | 5962 / 1046 / 980 |

In VBR the target change did nothing for 30 to 60 seconds (the busy scene sent
11% more meanwhile) and took over a minute to come back after the restore. In
CBR the stream was on the new rate within a second of the cut, and back within
a second of the restore. CBR without the target change behaved like VBR
without it, so opening in CBR on an unpatched FFmpeg costs nothing. 96 kbps is
below what that still scene can reach: the key frame every 5 seconds takes
half of the 109. VP9 followed the target within a second in both modes, with
no errors (still scene 1876 to 405 kbps VBR, 2218 to 210 CBR; the key frames
are most of what is left).

Those numbers come from an FFmpeg without the patch: the stock `qmax` block
copies libvpx's whole config and applies it again, so the harness writes the
new target into libvpx's copy and changes `qmax`, which ends in the same
`vpx_codec_enc_config_set` call. That tests libvpx, not the patched wrapper.

The patched wrapper was then tested on the first build that carried it (Build
Windows run 48034683064 and Build Linux arm64 run 48034677260, both dispatched
from `main` at 81c76c8 on 2026-12-08, neither published). It compiled on both.
On the Windows LGPL archive the repro's `patched` set, which writes nothing
into libvpx's config, gave the CBR + target numbers above with no errors: VP8
still 437 to 113 kbps and back to 440, slow motion 748 to 200, busy 5978 to
1063, each within a second of the cut and of the restore; VP9 busy 3339 to
1018 (VBR). Writing `bit_rate` alone, with `qmax` untouched, worked too.

One thing the `qmax` set showed: with the target passed on, a higher `qmax`
is no longer free. On the busy scene cut to 1000 kbps a fixed `qmax` of 50
held the rate at an average quantiser of 31 and was back at 5970 kbps after
the restore; with 63, fixed or raised with the cut as Agent does, the same rate
came at an average quantiser of 48 and the stream was still at 5100-5200 kbps
a minute after the restore. The higher `qmax` only pays when the target cannot
be reached below it: the still scene cut to 96 kbps settled at 145 kbps with
50, 130 with 56 and 109 with 63.

Published on 2026-12-08: the `v9.1` tag was moved to 97c05ae, which rebuilt
every platform, and the archives were on files.ispyconnect.com/libs/ by 11:30
UTC, GPL and LGPL. A GPL `ffmpeg9.1` folder downloaded before then holds DLLs without this
patch, and VP8 there ignores a changed rate even though Agent opens it in CBR.

Tested in Agent on the Pi on 2026-12-08 and 09: a WebRTC live view in Chrome
of a still 1024x768 scene that needs 150 to 170 kbps, the link limited with
clumsy (which drops what is over the limit and queues nothing). With this
patch and the CBR open the stream follows the congestion controller's rate.
Limited to about 110 kbps it stays up, with 0 to 2 seconds without a frame in
a 40 second cap. Limited to about 75 kbps it still stalls, for 3 to 20 seconds
in 45: the scene at the hardest quantiser plus its key frames does not fit,
which is the encoder's floor and nothing this patch can change.

Build the repro outside this folder, or delete its `bin` and `obj`, so they are
not copied into the Docker build context.

Not reported upstream. Check the hunks after each FFmpeg version bump and run
the repro after a libvpx bump.

## Dropped: 0002-rtsp-limit-the-number-of-redirects.patch

Was a backport of FFmpeg master `f5d4fd186c` ("avformat/rtsp: limit the number
of redirects", 8 redirects then `AVERROR(EIO)`) for 9.0.2. FFmpeg 9.1 ships the
same change, so the file was removed when the build moved to 9.1 (applying it
again made `patch` ignore both hunks and fail the build).
