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

## Dropped: 0002-rtsp-limit-the-number-of-redirects.patch

Was a backport of FFmpeg master `f5d4fd186c` ("avformat/rtsp: limit the number
of redirects", 8 redirects then `AVERROR(EIO)`) for 9.0.2. FFmpeg 9.1 ships the
same change, so the file was removed when the build moved to 9.1 (applying it
again made `patch` ignore both hunks and fail the build).
