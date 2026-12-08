// What does libvpx (through FFmpeg's libvpxenc wrapper) do when the target bitrate changes
// mid-stream? Encodes a synthetic 1920x1080 10 fps scene with Agent's WebRTC VP8 / VP9 settings,
// cuts the rate, restores it, and prints kbps and the average quantiser per 10 seconds.
//
//   dotnet run -c Release -- <folder with the FFmpeg DLLs> [set] [noise]
//
// Sets for an FFmpeg WITH patch 0005 (the rate reaches libvpx only through avctx->bit_rate):
// patched = VP8 in CBR and VP9, as Agent's ApplyBitrate writes it and with bit_rate alone
// qmax    = VP8 in CBR: a fixed qmax of 50 / 56 / 63 against raising qmax with the cut
//
// Sets for an FFmpeg WITHOUT the patch. The stock wrapper never passes a changed bit_rate on,
// but its qmax block copies libvpx's whole config and re-applies it, so writing
// rc_target_bitrate into libvpx's copy of the config and then changing qmax ends in the same
// vpx_codec_enc_config_set call the patch makes ("+target" scenarios). "qmax-only" scenarios
// leave the target alone, which is what an unpatched FFmpeg does with Agent's ApplyBitrate.
// The offsets into libvpx's structs are for Win64 and are checked at open.
// all   = VP8, still and slowly moving scene, VBR and CBR
// extra = VP8, CBR without the target change, and a busy scene that fills its target
// vp9   = the same for VP9
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using static FFmpeg.AutoGen.ffmpeg;

internal static unsafe class Program
{
    private sealed class Scenario
    {
        public string Name;
        public bool Moving;         // false = still scene with sensor noise
        public bool Cbr;            // open with rc_min_rate == rc_max_rate == bit_rate
        public bool Target;         // pass the new target to libvpx (what the patch does)
        public int CutAt = 60, RestoreAt = 240, End = 300;
        public long CutBitrate = 96_000;
        public int Overshoot = -1;  // overshoot-pct, -1 = libvpx default
        public int BufferMs = 200;  // Agent: rc_buffer_size = bit_rate / 5
        public double Noise;        // 0 = the default
        public bool Vp9;
        public bool RateOnly;       // write bit_rate and leave qmax alone
        public int OpenQmax;        // 0 = Agent's 50
        public double[] Kbps;       // per stream second
        public double[] Q;          // average quantiser per stream second
        public int[] Keys;
        public string Info = "";
    }

    private const int Fps = 10;
    private static int _w = 1920, _h = 1080;
    private static double _noise = 0.6;

    private static int Main(string[] args)
    {
        string dlls = args[0];
        string what = args.Length > 1 ? args[1] : "all";
        if (args.Length > 2) _noise = double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
        if (args.Length > 4) { _w = int.Parse(args[3]); _h = int.Parse(args[4]); }

        Environment.SetEnvironmentVariable("PATH", dlls + ";" + Environment.GetEnvironmentVariable("PATH"));
        foreach (var n in new[] { "libwinpthread-1.dll", "avutil-61.dll", "swresample-7.dll", "avcodec-63.dll" })
            System.Runtime.InteropServices.NativeLibrary.Load(System.IO.Path.Combine(dlls, n));
        ffmpeg.RootPath = dlls;
        DynamicallyLoadedBindings.Initialize();
        av_log_set_level(AV_LOG_ERROR);
        Console.WriteLine("libavcodec " + (avcodec_version() >> 16) + "." + ((avcodec_version() >> 8) & 0xFF) + "  " + _w + "x" + _h + " @ " + Fps + " fps, noise " + _noise);

        var list = new List<Scenario>();
        if (what == "calib")
        {
            list.Add(new Scenario { Name = "still VBR", End = 40, CutAt = 999, RestoreAt = 999 });
            list.Add(new Scenario { Name = "still CBR", Cbr = true, End = 40, CutAt = 999, RestoreAt = 999 });
            list.Add(new Scenario { Name = "moving VBR", Moving = true, End = 40, CutAt = 999, RestoreAt = 999 });
            list.Add(new Scenario { Name = "moving CBR", Moving = true, Cbr = true, End = 40, CutAt = 999, RestoreAt = 999 });
        }
        else if (what == "vp9")
        {
            list.Add(new Scenario { Name = "VP9 still VBR qmax-only (today)", Vp9 = true, RestoreAt = 150, End = 200 });
            list.Add(new Scenario { Name = "VP9 still VBR +target (patch)", Vp9 = true, Target = true, RestoreAt = 150, End = 200 });
            list.Add(new Scenario { Name = "VP9 still CBR +target", Vp9 = true, Cbr = true, Target = true, RestoreAt = 150, End = 200 });
            list.Add(new Scenario { Name = "VP9 busy VBR +target (patch)", Vp9 = true, Moving = true, Noise = 3.5, Target = true, CutBitrate = 500_000, RestoreAt = 150, End = 200 });
            list.Add(new Scenario { Name = "VP9 busy CBR +target", Vp9 = true, Moving = true, Noise = 3.5, Cbr = true, Target = true, CutBitrate = 500_000, RestoreAt = 150, End = 200 });
        }
        else if (what == "qmax")
        {
            // Patched FFmpeg: is the qmax raise still worth having, or is a fixed qmax better?
            list.Add(new Scenario { Name = "VP8 busy CBR, qmax 50 fixed", Cbr = true, Moving = true, Noise = 3.5, CutBitrate = 1_000_000, RateOnly = true });
            list.Add(new Scenario { Name = "VP8 busy CBR, qmax 56 fixed", Cbr = true, Moving = true, Noise = 3.5, CutBitrate = 1_000_000, RateOnly = true, OpenQmax = 56 });
            list.Add(new Scenario { Name = "VP8 busy CBR, qmax 63 fixed", Cbr = true, Moving = true, Noise = 3.5, CutBitrate = 1_000_000, RateOnly = true, OpenQmax = 63 });
            list.Add(new Scenario { Name = "VP8 busy CBR, qmax raised with the cut (Agent)", Cbr = true, Moving = true, Noise = 3.5, CutBitrate = 1_000_000 });
            list.Add(new Scenario { Name = "VP8 slow motion CBR, qmax 50 fixed", Cbr = true, Moving = true, CutBitrate = 200_000, RateOnly = true });
            list.Add(new Scenario { Name = "VP8 slow motion CBR, qmax 56 fixed", Cbr = true, Moving = true, CutBitrate = 200_000, RateOnly = true, OpenQmax = 56 });
            list.Add(new Scenario { Name = "VP8 slow motion CBR, qmax 63 fixed", Cbr = true, Moving = true, CutBitrate = 200_000, RateOnly = true, OpenQmax = 63 });
            list.Add(new Scenario { Name = "VP8 still CBR, qmax 56 fixed", Cbr = true, RateOnly = true, OpenQmax = 56 });
            list.Add(new Scenario { Name = "VP8 still CBR, qmax 63 fixed", Cbr = true, RateOnly = true, OpenQmax = 63 });
        }
        else if (what == "patched")
        {
            // For an FFmpeg WITH patch 0005: nothing is written into libvpx's config, the rate
            // reaches it only through avctx->bit_rate. "as Agent" = what ApplyBitrate writes.
            list.Add(new Scenario { Name = "VP8 still CBR, as Agent (qmax + bit_rate)", Cbr = true });
            list.Add(new Scenario { Name = "VP8 still CBR, bit_rate only", Cbr = true, RateOnly = true });
            list.Add(new Scenario { Name = "VP8 slow motion CBR, as Agent", Cbr = true, Moving = true, CutBitrate = 200_000 });
            list.Add(new Scenario { Name = "VP8 busy CBR, as Agent", Cbr = true, Moving = true, Noise = 3.5, CutBitrate = 1_000_000 });
            list.Add(new Scenario { Name = "VP8 busy CBR, bit_rate only", Cbr = true, Moving = true, Noise = 3.5, CutBitrate = 1_000_000, RateOnly = true });
            list.Add(new Scenario { Name = "VP9 still VBR, as Agent", Vp9 = true, RestoreAt = 150, End = 200 });
            list.Add(new Scenario { Name = "VP9 busy VBR, as Agent", Vp9 = true, Moving = true, Noise = 3.5, CutBitrate = 500_000, RestoreAt = 150, End = 200 });
            list.Add(new Scenario { Name = "VP9 busy VBR, bit_rate only", Vp9 = true, Moving = true, Noise = 3.5, CutBitrate = 500_000, RestoreAt = 150, End = 200, RateOnly = true });
        }
        else if (what == "extra")
        {
            list.Add(new Scenario { Name = "still CBR qmax-only (CBR on an unpatched FFmpeg)", Cbr = true });
            list.Add(new Scenario { Name = "moving CBR qmax-only (CBR on an unpatched FFmpeg)", Cbr = true, Moving = true, CutBitrate = 200_000 });
            list.Add(new Scenario { Name = "busy VBR qmax-only (today)", Moving = true, Noise = 3.5, CutBitrate = 1_000_000 });
            list.Add(new Scenario { Name = "busy VBR +target (patch)", Moving = true, Noise = 3.5, Target = true, CutBitrate = 1_000_000 });
            list.Add(new Scenario { Name = "busy CBR qmax-only (CBR on an unpatched FFmpeg)", Moving = true, Noise = 3.5, Cbr = true, CutBitrate = 1_000_000 });
            list.Add(new Scenario { Name = "busy CBR +target", Moving = true, Noise = 3.5, Cbr = true, Target = true, CutBitrate = 1_000_000 });
        }
        else
        {
            list.Add(new Scenario { Name = "still VBR qmax-only (today)" });
            list.Add(new Scenario { Name = "still VBR +target (patch)", Target = true });
            list.Add(new Scenario { Name = "still VBR +target, cut at 10s", Target = true, CutAt = 10, RestoreAt = 190, End = 250 });
            list.Add(new Scenario { Name = "still CBR +target", Cbr = true, Target = true });
            list.Add(new Scenario { Name = "still CBR +target, overshoot 15", Cbr = true, Target = true, Overshoot = 15 });
            list.Add(new Scenario { Name = "still CBR +target, buffer 1000ms", Cbr = true, Target = true, BufferMs = 1000 });
            list.Add(new Scenario { Name = "moving VBR qmax-only (today)", Moving = true, CutBitrate = 200_000 });
            list.Add(new Scenario { Name = "moving VBR +target (patch)", Moving = true, Target = true, CutBitrate = 200_000 });
            list.Add(new Scenario { Name = "moving CBR +target", Moving = true, Cbr = true, Target = true, CutBitrate = 200_000 });
        }

        Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 3) }, Run);

        foreach (var s in list)
        {
            Console.WriteLine();
            Console.WriteLine("== " + s.Name + "   " + s.Info);
            Console.WriteLine("   cut to " + s.CutBitrate / 1000 + " kbps at " + s.CutAt + " s, restored at " + s.RestoreAt + " s");
            var sb = new StringBuilder();
            for (int t = 0; t < s.End; t += 10)
            {
                int n = Math.Min(10, s.End - t);
                double k = s.Kbps.Skip(t).Take(n).Average();
                double q = s.Q.Skip(t).Take(n).Average();
                int keys = s.Keys.Skip(t).Take(n).Sum();
                sb.AppendLine(string.Format("   {0,3}-{1,3} s  {2,7:F0} kbps   q {3,4:F1}   keys {4}", t, t + n, k, q, keys));
            }
            Console.Write(sb);
            if (s.CutAt < s.End)
            {
                Console.Write("   per second from the cut: ");
                for (int t = s.CutAt - 2; t < Math.Min(s.End, s.CutAt + 14); t++) Console.Write(s.Kbps[t].ToString("F0") + (s.Keys[t] > 0 ? "k " : " "));
                Console.WriteLine();
                Console.Write("   per second from the restore: ");
                for (int t = s.RestoreAt - 2; t < Math.Min(s.End, s.RestoreAt + 10); t++) Console.Write(s.Kbps[t].ToString("F0") + (s.Keys[t] > 0 ? "k " : " "));
                Console.WriteLine();
            }
        }
        return 0;
    }

    private static void Run(Scenario s)
    {
        AVCodec* codec = avcodec_find_encoder_by_name(s.Vp9 ? "libvpx-vp9" : "libvpx");
        if (codec == null) throw new Exception("no libvpx");
        AVCodecContext* ctx = avcodec_alloc_context3(codec);
        ctx->width = _w;
        ctx->height = _h;
        ctx->time_base = new AVRational { num = 1, den = 90000 };
        ctx->framerate = new AVRational { num = Fps, den = 1 };
        ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
        ctx->gop_size = Fps * 5;
        ctx->keyint_min = Fps * 5;

        // SetupVP8Encoder
        long pixels = (long)_w * _h;
        int cpuUsed = pixels >= 2560L * 1440 ? 10 : pixels >= 1280L * 720 ? 8 : 6;
        av_opt_set_int(ctx->priv_data, "cpu-used", cpuUsed, 0);
        av_opt_set_int(ctx->priv_data, "static-thresh", 1, 0);
        av_opt_set(ctx->priv_data, "deadline", "realtime", 0);
        av_opt_set_int(ctx->priv_data, "lag-in-frames", 0, 0);
        av_opt_set_int(ctx->priv_data, "auto-alt-ref", 0, 0);
        av_opt_set_int(ctx->priv_data, "error-resilient", 1, 0);
        ctx->qmin = 15;
        ctx->qmax = 50;
        ctx->thread_count = 2;

        // FormatHelper.SetBitrateParameters(ctx, 0.3, 2.0, local)
        int q0 = 15, q1 = 50;
        double bpp = 0.6;
        if (s.Vp9)
        {
            // SetupVP9Encoder
            av_opt_set_int(ctx->priv_data, "cpu-used", 8, 0);
            av_opt_set_int(ctx->priv_data, "static-thresh", 0, 0);
            av_opt_set_int(ctx->priv_data, "error-resilient", 0, 0);
            av_opt_set_int(ctx->priv_data, "tile-columns", 2, 0);
            av_opt_set_int(ctx->priv_data, "frame-parallel", 1, 0);
            av_opt_set_int(ctx->priv_data, "aq-mode", 1, 0);
            ctx->qmin = q0 = 4;
            ctx->qmax = q1 = 56;
            ctx->thread_count = 1;
            bpp = 0.1;
        }
        if (s.OpenQmax > 0) ctx->qmax = q1 = s.OpenQmax;
        long calc = (long)(pixels * bpp * Fps);
        (long lo, long hi) = pixels <= 1280L * 720 ? (1_200_000L, 2_500_000L) : (2_000_000L, 6_000_000L);
        long open = Math.Clamp(calc, lo, hi);
        ctx->bit_rate = open;
        ctx->rc_min_rate = (long)(open * 0.75);
        ctx->rc_max_rate = (long)(open * 1.20);
        ctx->rc_buffer_size = (int)(open * s.BufferMs / 1000);
        ctx->bit_rate_tolerance = (int)(open * 0.15);
        if (s.Cbr)
        {
            ctx->rc_min_rate = open;
            ctx->rc_max_rate = open;
        }
        if (s.Overshoot >= 0) av_opt_set_int(ctx->priv_data, "overshoot-pct", s.Overshoot, 0);

        int r = avcodec_open2(ctx, codec, null);
        if (r < 0) throw new Exception("open failed " + r);

        // libvpx's own copy of the config: VPxContext { AVClass*; vpx_codec_ctx encoder; ... },
        // vpx_codec_ctx.config.enc at +40 (long is 4 bytes on Win64).
        byte* cfg = *(byte**)((byte*)ctx->priv_data + 8 + 40);
        uint gw = *(uint*)(cfg + 12), gh = *(uint*)(cfg + 16), usage = *(uint*)(cfg + 72);
        uint tgt = *(uint*)(cfg + 112), qmn = *(uint*)(cfg + 116), qmx = *(uint*)(cfg + 120);
        uint under = *(uint*)(cfg + 124), over = *(uint*)(cfg + 128), bsz = *(uint*)(cfg + 132), bini = *(uint*)(cfg + 136), bopt = *(uint*)(cfg + 140);
        if (gw != _w || gh != _h || tgt != (uint)Math.Round(open / 1000.0) || qmn != q0 || qmx != q1 || (s.Vp9 && *(uint*)(cfg + 196) != tgt))
            throw new Exception("config layout is not what was assumed: " + gw + "x" + gh + " target " + tgt + " q " + qmn + "-" + qmx);
        s.Info = "open " + open / 1000 + " kbps, end_usage " + (usage == 0 ? "VBR" : usage == 1 ? "CBR" : usage.ToString())
                 + ", undershoot " + under + " overshoot " + over + ", buffer " + bsz + "/" + bini + "/" + bopt + " ms";

        AVFrame* frame = av_frame_alloc();
        frame->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P;
        frame->width = _w;
        frame->height = _h;
        av_frame_get_buffer(frame, 32);
        AVPacket* pkt = av_packet_alloc();

        byte[] bas = MakeBase(_w, _h);
        s.Kbps = new double[s.End];
        s.Q = new double[s.End];
        s.Keys = new int[s.End];
        var qn = new int[s.End];
        uint rng = 0x9E3779B9u ^ (uint)s.Name.GetHashCode();
        if (rng == 0) rng = 1;
        int k16 = (int)((s.Noise > 0 ? s.Noise : _noise) * 65536 / 147.8);
        long current = open;

        for (int f = 0; f < s.End * Fps; f++)
        {
            int sec = f / Fps;
            long want = sec >= s.CutAt && sec < s.RestoreAt ? s.CutBitrate : open;
            if (want != current)
            {
                // ApplyBitrate
                double ratio = Math.Clamp((double)want / open, 0.05, 1.0);
                int delta = (int)Math.Round(6.0 * Math.Log2(1.0 / ratio));
                if (!s.RateOnly) ctx->qmax = Math.Clamp(q1 + delta, q1, 63);
                ctx->bit_rate = want;
                ctx->rc_max_rate = want;
                ctx->rc_min_rate = (long)(want * 0.75);
                if (s.Target) { *(uint*)(cfg + 112) = (uint)(want / 1000); if (s.Vp9) *(uint*)(cfg + 196) = (uint)(want / 1000); }
                current = want;
            }

            av_frame_make_writable(frame);
            int shift = s.Moving ? (f * 3) % _w : 0;
            fixed (byte* b = bas)
            {
                for (int y = 0; y < _h; y++)
                {
                    byte* dst = frame->data[0] + (long)y * frame->linesize[0];
                    byte* src = b + (long)y * _w;
                    for (int x = 0; x < _w; x++)
                    {
                        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                        int sum = (int)(rng & 0xFF) + (int)((rng >> 8) & 0xFF) + (int)((rng >> 16) & 0xFF) + (int)(rng >> 24) - 510;
                        int sx = x + shift; if (sx >= _w) sx -= _w;
                        int v = src[sx] + ((sum * k16) >> 16);
                        dst[x] = (byte)(v < 16 ? 16 : v > 235 ? 235 : v);
                    }
                }
                for (int y = 0; y < _h / 2; y++)
                {
                    new Span<byte>(frame->data[1] + (long)y * frame->linesize[1], _w / 2).Fill(128);
                    new Span<byte>(frame->data[2] + (long)y * frame->linesize[2], _w / 2).Fill(128);
                }
            }
            frame->pts = (long)f * 90000 / Fps;
            frame->pict_type = AVPictureType.AV_PICTURE_TYPE_NONE;

            r = avcodec_send_frame(ctx, frame);
            if (r < 0) throw new Exception(s.Name + ": send_frame " + r + " at frame " + f);
            while (avcodec_receive_packet(ctx, pkt) >= 0)
            {
                s.Kbps[sec] += pkt->size * 8 / 1000.0;
                if ((pkt->flags & AV_PKT_FLAG_KEY) != 0) s.Keys[sec]++;
                ulong sdSize = 0;
                byte* sd = av_packet_get_side_data(pkt, AVPacketSideDataType.AV_PKT_DATA_QUALITY_STATS, &sdSize);
                if (sd != null && sdSize >= 4) { s.Q[sec] += *(int*)sd / (double)FF_QP2LAMBDA; qn[sec]++; }
                av_packet_unref(pkt);
            }
        }
        for (int i = 0; i < s.End; i++) if (qn[i] > 0) s.Q[i] /= qn[i];

        av_packet_free(&pkt);
        av_frame_free(&frame);
        avcodec_free_context(&ctx);
    }

    // A picture with large shapes, edges and fine texture, so a key frame costs something and a
    // sideways shift is real motion.
    private static byte[] MakeBase(int w, int h)
    {
        var b = new byte[w * h];
        var rnd = new Random(12345);
        var tex = new double[64 * 64];
        for (int i = 0; i < tex.Length; i++) tex[i] = rnd.NextDouble() - 0.5;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double v = 120
                    + 40 * Math.Sin(x * 2 * Math.PI / w * 3 + y * 0.004)
                    + 25 * Math.Sin(y * 2 * Math.PI / h * 5)
                    + 18 * Math.Sin((x + y) * 0.11)
                    + 6 * Math.Sin(x * 0.35) * Math.Sin(y * 0.29)
                    + 1.5 * tex[(y & 63) * 64 + (x & 63)]
                    + ((x / 160 + y / 120) % 2 == 0 ? 12 : -12);
                b[y * w + x] = (byte)Math.Clamp(v, 16, 235);
            }
        }
        return b;
    }
}

