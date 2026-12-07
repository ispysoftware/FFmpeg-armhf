/*
 * libswresample/x86/resample.asm uses memory below rsp on win64, which has no red zone.
 *
 * One thread resamples 48 kHz stereo float to 16 kHz mono s16 in a loop. A second thread
 * interrupts it with special user-mode APCs (QueueUserAPC2), which the kernel delivers
 * asynchronously by pushing a frame below the interrupted thread's stack pointer. The APC
 * routine does nothing. Any output that differs from an undisturbed run is a failure.
 *
 * Build (MSVC, x64):  cl /O2 swr_redzone.c
 * Run:                swr_redzone avutil-NN.dll swresample-N.dll [seconds]
 * The libraries are loaded by name so that no FFmpeg headers are needed to build this.
 * Needs Windows 10 2004 or later for QueueUserAPC2.
 */
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <malloc.h>
#include <math.h>

typedef struct SwrContext SwrContext;
static SwrContext *(*swr_alloc)(void);
static int (*swr_init)(SwrContext *s);
static int (*swr_convert)(SwrContext *s, uint8_t *const *out, int out_count,
                          const uint8_t *const *in, int in_count);
static void (*swr_free)(SwrContext **s);
static int (*av_opt_set)(void *obj, const char *name, const char *val, int search_flags);

#define IN_RATE   48000
#define OUT_RATE  16000
#define FRAME     2880          /* 60 ms, an Opus frame */
#define FRAMES    34            /* about 2 s per pass */
#define OUT_MAX   (FRAMES * (FRAME / 3 + 64))

static float   in_l[FRAMES][FRAME], in_r[FRAMES][FRAME];
static int16_t ref_out[OUT_MAX], out[OUT_MAX];
static HANDLE  worker;
static volatile LONG stop;
static volatile LONG64 queued, delivered;

/* Touches nothing the resampler uses. */
static VOID CALLBACK count_apc(ULONG_PTR arg) { (void)arg; InterlockedIncrement64(&delivered); }

static DWORD WINAPI storm(LPVOID unused)
{
    typedef BOOL (WINAPI *queue_apc2)(PAPCFUNC, HANDLE, ULONG_PTR, int);
    queue_apc2 q = (queue_apc2)GetProcAddress(GetModuleHandleA("kernel32.dll"), "QueueUserAPC2");
    (void)unused;
    if (!q) { fprintf(stderr, "QueueUserAPC2 not available\n"); ExitProcess(2); }
    while (!stop) {
        volatile int spin;
        /* One at a time: special APCs can interrupt one another, and a pile-up
         * of nested ones would overflow the stack, which is not the bug. */
        if (delivered == queued &&
            q(count_apc, worker, 0, 1 /* QUEUE_USER_APC_FLAGS_SPECIAL_USER_APC */))
            queued++;
        for (spin = 0; spin < 20000; spin++) ;
    }
    return 0;
}

/* One pass over the input with a fresh context. Returns samples written, or a negative error. */
static __declspec(noinline) int pass(int16_t *dst)
{
    SwrContext *s = swr_alloc();
    int total = 0, f, ret;
    av_opt_set(s, "in_chlayout",     "stereo", 0);
    av_opt_set(s, "in_sample_fmt",   "fltp",   0);
    av_opt_set(s, "in_sample_rate",  "48000",  0);
    av_opt_set(s, "out_chlayout",    "mono",   0);
    av_opt_set(s, "out_sample_fmt",  "s16",    0);
    av_opt_set(s, "out_sample_rate", "16000",  0);
    if ((ret = swr_init(s)) < 0) { swr_free(&s); return ret; }
    for (f = 0; f < FRAMES; f++) {
        const uint8_t *in[2] = { (const uint8_t *)in_l[f], (const uint8_t *)in_r[f] };
        uint8_t *o[1] = { (uint8_t *)(dst + total) };
        ret = swr_convert(s, o, FRAME / 3 + 64, in, FRAME);
        if (ret < 0) { swr_free(&s); return ret; }
        total += ret;
    }
    swr_free(&s);
    return total;
}

/* Whether the frame the kernel pushes reaches [rsp-0x10] depends on where rsp happens to
 * sit (the frame is aligned for the extended state), so run the pass at four stack depths. */
static __declspec(noinline) int pass_at(int16_t *dst, int shift)
{
    volatile char *pad = (volatile char *)_alloca(16 * (size_t)shift + 16);
    pad[0] = 0;
    return pass(dst);
}

int main(int argc, char **argv)
{
    HMODULE avutil, swr;
    double seconds = argc > 3 ? atof(argv[3]) : 10.0;
    int ref_n, n, f, i;
    long passes = 0, bad = 0;
    int first_err = 0;
    ULONGLONG end;
    HANDLE th;

    if (argc < 3) { fprintf(stderr, "usage: %s avutil.dll swresample.dll [seconds]\n", argv[0]); return 2; }
    avutil = LoadLibraryA(argv[1]);
    swr    = LoadLibraryA(argv[2]);
    if (!avutil || !swr) { fprintf(stderr, "could not load the libraries\n"); return 2; }
    swr_alloc   = (void *)GetProcAddress(swr, "swr_alloc");
    swr_init    = (void *)GetProcAddress(swr, "swr_init");
    swr_convert = (void *)GetProcAddress(swr, "swr_convert");
    swr_free    = (void *)GetProcAddress(swr, "swr_free");
    av_opt_set  = (void *)GetProcAddress(avutil, "av_opt_set");
    if (!swr_alloc || !swr_init || !swr_convert || !swr_free || !av_opt_set) { fprintf(stderr, "missing export\n"); return 2; }

    for (f = 0; f < FRAMES; f++)
        for (i = 0; i < FRAME; i++) {
            double t = (double)(f * FRAME + i) / IN_RATE;
            in_l[f][i] = (float)(0.3 * sin(2 * 3.14159265358979 * 440 * t));
            in_r[f][i] = (float)(0.3 * sin(2 * 3.14159265358979 * 1000 * t));
        }

    {
        /* ProcessUserShadowStackPolicy = 15; bit 0 = EnableUserShadowStack */
        DWORD pol[2] = { 0, 0 };
        if (GetProcessMitigationPolicy(GetCurrentProcess(), (PROCESS_MITIGATION_POLICY)15, pol, sizeof(DWORD)))
            printf("user shadow stack: %s\n", (pol[0] & 1) ? "on" : "off");
    }

    ref_n = pass(ref_out);
    if (ref_n < 0) { fprintf(stderr, "undisturbed pass failed: %d\n", ref_n); return 2; }

    DuplicateHandle(GetCurrentProcess(), GetCurrentThread(), GetCurrentProcess(), &worker,
                    THREAD_SET_CONTEXT, FALSE, 0);
    th = CreateThread(NULL, 0, storm, NULL, 0, NULL);

    end = GetTickCount64() + (ULONGLONG)(seconds * 1000);
    while (GetTickCount64() < end) {
        n = pass_at(out, (int)(passes & 3));
        passes++;
        if (n != ref_n || memcmp(out, ref_out, (size_t)ref_n * sizeof(int16_t))) {
            if (!bad) first_err = n;
            bad++;
        }
    }
    stop = 1;
    WaitForSingleObject(th, INFINITE);

    printf("passes %ld, APCs delivered %lld, passes with wrong output %ld\n", passes, (long long)delivered, bad);
    if (bad)
        printf("first wrong pass returned %d (undisturbed: %d samples)\n", first_err, ref_n);
    return bad != 0;
}
