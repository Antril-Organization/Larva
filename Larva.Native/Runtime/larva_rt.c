/*
 * Larva native runtime for ahead-of-time executables: Windows x64 (MSVC or clang-cl), Linux and macOS (gcc or clang).
 *
 * The same C ABI as the in-process runtime the JITs use (Larva.Native.NativeRuntime): heap cells, gc objects with a
 * header before the payload (reference count, size, arena region, mark bit), arrays, regions, pins, polls and panics.
 *
 * Tracing collection is generational. Young objects are made in a nursery (bump allocation in zeroed blocks, inline in
 * compiled code) and a minor collection copies the reachable ones out to the old generation, updating the references to
 * them: every object carries its type (a map of where it holds handles, emitted by the back end), so its fields are known
 * precisely. The stack, registers, heap cells and globals are scanned conservatively (any word that points into an
 * object); a young object such a word points at is pinned instead of copied, and its block stays. The old generation is
 * a non-moving mark-sweep (size-class chunks and large blocks), marked precisely through the types; objects made without
 * a type are scanned word by word and never move. Heap cells (owned memory: arrays, boxes) are traced like objects: one
 * stays while a root, a live object or a live cell holds its address, and is freed otherwise.
 *
 * Exceptions are Windows SEH (Larva code raises them with RaiseException); the entry point wraps the program in a
 * __try/__except that reports a Larva exception nobody caught.
 *
 * On Linux and macOS (POSIX) code is compiled by LLVM with exceptions as a flag (larva_exception, set by a throw and
 * checked after every call) and without stack maps: the slots that may hold handles stay in memory, so the collector
 * scans the thread's stack conservatively (after spilling the callee-saved registers), like heap cells.
 *
 * A collection is due once as many objects were allocated as there were alive after the last one (at least 4096), and as
 * many bytes: the work of collecting (marking what lives) stays proportional to the work of allocating, however large the
 * heap grows. Arrays of numbers are marked without being scanned.
 *
 * Threads (System.Threading) run in parallel. While more than one runs, each allocates young objects in a nursery block
 * of its own (through the runtime: compiled code's inline path is off) and the runtime's shared state is locked. A
 * collection stops the world: the thread that starts it waits until every other one is stopped at a safepoint (every
 * loop of a program that starts threads polls) or blocked in the runtime (sleeping, joining, waiting for a lock or a
 * condition, reading), each having saved its registers and stack pointer, and scans every stack.
 *
 * Environment: LARVA_GC_STRESS=1 collects at every safepoint, LARVA_GC_THRESHOLD=n sets the allocations between
 * collections, LARVA_STATS=1 prints counters to stderr at exit, LARVA_GC_QUARANTINE=1 poisons collected objects and never
 * reuses their memory (a use after collection then reads the poison every run), LARVA_GC_NOSMALL=1 puts every object on the
 * general path (no small-object chunks), to tell their bugs apart.
 */
#if !defined(_WIN32) && !defined(__APPLE__) && !defined(_GNU_SOURCE)
#define _GNU_SOURCE /* pthread_getattr_np */
#endif
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <math.h>
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <winsvc.h>
#include <psapi.h>
#include <intrin.h>
#include <shellapi.h>
#include <malloc.h>
#define larva_exit(code) ExitProcess(code)
#define larva_aligned_alloc(size, align) _aligned_malloc(size, align)
#define larva_aligned_free(block) _aligned_free(block)
#else
#include <pthread.h>
#include <sched.h>
#include <setjmp.h>
#include <unistd.h>
#include <sys/mman.h>
#define larva_exit(code) (fflush(stdout), fflush(stderr), _Exit(code))
static void *larva_aligned_alloc(size_t size, size_t align) {
    void *block = NULL;
    return posix_memalign(&block, align < sizeof(void *) ? sizeof(void *) : align, size) == 0 ? block : NULL;
}
#define larva_aligned_free(block) free(block)
#define _strtoi64 strtoll
#endif

/*
 * COLD: code that runs once or rarely (start-up, the command line, files and folders, numbers as text, crash reports,
 * starting threads) is compiled for size between #pragma optimize("s", on) and ("", on); the collector, allocation,
 * polls, barriers, copies and writes stay compiled for speed. (MSVC; other compilers ignore the pragma.)
 */
#ifndef _MSC_VER
#pragma GCC diagnostic ignored "-Wunknown-pragmas"
#endif

/* The shared runtime (larva_rt.dll) and POSIX keep the diagnostics (see "Diagnostics" below); Windows programs have them
   when built with LARVA_DIAGNOSTICS=1. */
#if (defined(LARVA_SHARED_RUNTIME) || !defined(_WIN32)) && !defined(LARVA_DIAGNOSTICS)
#define LARVA_DIAGNOSTICS 1
#endif

/*
 * ── Without the C runtime (Windows executables and DLLs) ──────────────────────────────────────────────────────────
 *
 * Programs link no C library: only kernel32 and ntdll (which also gives memcmp, strlen, wcslen, __chkstk and
 * __C_specific_handler, the SEH handler compiled code uses). memcpy, memmove and memset are here (ntdll's are slower). What the runtime used from the C
 * library is here, under the same names (macros), on Windows' own services:
 *
 * - memory: the process heap (HeapAlloc);
 * - stdin, stdout, stderr and files: handles with a buffer of their own (WriteFile, ReadFile), stdout and stderr in text
 *   mode as the C library had them ("\n" written as "\r\n", "\r\n" read as "\n"), a console written at once;
 * - printf and friends for what the runtime prints (integers, strings, pointers, %g and %f of doubles); doubles to text
 *   and back (strtod) exactly, correctly rounded (ties to even), as the C library did;
 * - the transcendental math functions (sin, exp, pow…) from ucrtbase.dll, loaded the first time one is used: the same
 *   results as before and as .NET (which uses them too); sqrt, floor and ceil here;
 * - the entry point (the command line split as the C library did, in UTF-8), thread-local storage's directory, _fltused.
 *
 * LARVA_SHARED_RUNTIME (larva_rt.dll, shared by Larva DLLs) keeps the C library, and so does LARVA_WITH_CRT (to compare).
 */
#if defined(_WIN32) && !defined(LARVA_SHARED_RUNTIME) && !defined(LARVA_WITH_CRT)
#define LARVA_NO_CRT 1

#pragma function(memcpy, memset, memmove)
#pragma function(sin, cos, tan, asin, acos, atan, atan2, exp, log, log10, pow, fmod, floor, ceil, sqrt, sqrtf, floorf, ceilf)

int _fltused = 0x9875;

/* Thread-local storage (__declspec(thread)): the directory the loader reads, as the C library's tlssup made it. */
ULONG _tls_index = 0;
#pragma data_seg(".tls")
char _tls_start = 0;
#pragma data_seg(".tls$ZZZ")
char _tls_end = 0;
#pragma data_seg()
#pragma section(".CRT$XLA", long, read)
#pragma section(".CRT$XLZ", long, read)
__declspec(allocate(".CRT$XLA")) PIMAGE_TLS_CALLBACK __xl_a = 0;
__declspec(allocate(".CRT$XLZ")) PIMAGE_TLS_CALLBACK __xl_z = 0;
#pragma section(".rdata$T", long, read)
__declspec(allocate(".rdata$T")) const IMAGE_TLS_DIRECTORY64 _tls_used = {
    (ULONGLONG)&_tls_start, (ULONGLONG)&_tls_end, (ULONGLONG)&_tls_index, (ULONGLONG)(&__xl_a + 1), 0, 0,
};

#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
/* ── Memory ── */

static HANDLE rt_heap;

static HANDLE rt_process_heap(void) {
    if (!rt_heap)
        rt_heap = GetProcessHeap();
    return rt_heap;
}

static void *rt_malloc(size_t size) { return HeapAlloc(rt_process_heap(), 0, size ? size : 1); }
static void *rt_calloc(size_t count, size_t size) { return HeapAlloc(rt_process_heap(), HEAP_ZERO_MEMORY, count * size ? count * size : 1); }
static void rt_free(void *block) {
    if (block)
        HeapFree(rt_process_heap(), 0, block);
}
static void *rt_realloc(void *block, size_t size) {
    if (!block)
        return rt_malloc(size);
    if (!size) {
        rt_free(block);
        return NULL;
    }
    return HeapReAlloc(rt_process_heap(), 0, block, size);
}

/* Aligned blocks: the heap's block is kept just before the aligned address. */
static void *rt_aligned_malloc(size_t size, size_t align) {
    if (align < sizeof(void *))
        align = sizeof(void *);
    uint8_t *raw = (uint8_t *)rt_malloc(size + align + sizeof(void *));
    if (!raw)
        return NULL;
    uintptr_t aligned = ((uintptr_t)raw + sizeof(void *) + align - 1) & ~(uintptr_t)(align - 1);
    ((void **)aligned)[-1] = raw;
    return (void *)aligned;
}
static void rt_aligned_free(void *block) {
    if (block)
        rt_free(((void **)block)[-1]);
}

static char *rt_strcpy(char *to, const char *from) {
    char *at = to;
    while ((*at++ = *from++) != 0) {
    }
    return to;
}

static wchar_t *rt_wcscpy(wchar_t *to, const wchar_t *from) {
    wchar_t *at = to;
    while ((*at++ = *from++) != 0) {
    }
    return to;
}

static int rt_wcscmp(const wchar_t *a, const wchar_t *b) {
    while (*a && *a == *b) {
        a++;
        b++;
    }
    return (int)*a - (int)*b;
}


static int rt_strcmp(const char *a, const char *b) {
    while (*a && *a == *b) {
        a++;
        b++;
    }
    return (int)(unsigned char)*a - (int)(unsigned char)*b;
}

/* qsort: a heap sort (the runtime sorts addresses and names: no recursion, no extra memory). */
static void rt_swap(uint8_t *a, uint8_t *b, size_t size) {
    for (size_t i = 0; i < size; i++) {
        uint8_t t = a[i];
        a[i] = b[i];
        b[i] = t;
    }
}
static void rt_sift(uint8_t *base, size_t root, size_t count, size_t size, int (*compare)(const void *, const void *)) {
    for (;;) {
        size_t child = 2 * root + 1;
        if (child >= count)
            return;
        if (child + 1 < count && compare(base + child * size, base + (child + 1) * size) < 0)
            child++;
        if (compare(base + root * size, base + child * size) >= 0)
            return;
        rt_swap(base + root * size, base + child * size, size);
        root = child;
    }
}
static void rt_qsort(void *items, size_t count, size_t size, int (*compare)(const void *, const void *)) {
    uint8_t *base = (uint8_t *)items;
    if (count < 2)
        return;
    for (size_t i = count / 2; i > 0; i--)
        rt_sift(base, i - 1, count, size, compare);
    for (size_t end = count - 1; end > 0; end--) {
        rt_swap(base, base + end * size, size);
        rt_sift(base, 0, end, size, compare);
    }
}

static int64_t rt_strtoi64(const char *text, char **end, int base) {
    (void)base;
    while (*text == ' ' || *text == '\t')
        text++;
    int negative = *text == '-';
    if (*text == '-' || *text == '+')
        text++;
    uint64_t value = 0;
    while (*text >= '0' && *text <= '9')
        value = value * 10 + (uint64_t)(*text++ - '0');
    if (end)
        *end = (char *)text;
    return negative ? -(int64_t)value : (int64_t)value;
}

static int64_t rt_atoll(const char *text) { return rt_strtoi64(text, NULL, 10); }

/* getenv: the value in one of a few buffers kept around (callers read it right away). */
static char *rt_getenv(const char *name) {
    static char *kept[8];
    static LONG next;
    DWORD size = GetEnvironmentVariableA(name, NULL, 0);
    if (!size)
        return NULL;
    char *value = (char *)rt_malloc(size);
    if (!value || GetEnvironmentVariableA(name, value, size) >= size) {
        rt_free(value);
        return NULL;
    }
    LONG slot = (InterlockedIncrement(&next) - 1) & 7;
    char *old = (char *)InterlockedExchangePointer((void **)&kept[slot], value);
    rt_free(old);
    return value;
}

static int64_t rt_time(int64_t *out) {
    FILETIME now;
    GetSystemTimeAsFileTime(&now);
    int64_t seconds = (int64_t)((((uint64_t)now.dwHighDateTime << 32 | now.dwLowDateTime) - 116444736000000000ULL) / 10000000ULL);
    if (out)
        *out = seconds;
    return seconds;
}

/* clock(): milliseconds since the process started, as the C library gives it on Windows. */
static LARGE_INTEGER rt_started;
static long rt_clock(void) {
    LARGE_INTEGER now, frequency;
    QueryPerformanceCounter(&now);
    QueryPerformanceFrequency(&frequency);
    if (!rt_started.QuadPart)
        rt_started = now;
    return (long)((now.QuadPart - rt_started.QuadPart) * 1000 / frequency.QuadPart);
}

#pragma optimize("", on)
/* ── Memory copies ── */
/*
 * memcpy, memmove and memset (compiled code and the runtime call them; ntdll's are slower than the C library's: a third of
 * the speed for large blocks). SSE2, unaligned 16-byte moves: up to 64 bytes with moves that overlap at the ends, then 64
 * a step (the destination aligned first), and past 2 MB stores that bypass the cache (the block will not fit in it).
 */
#define RT_STREAM_FROM (2u << 20)

/* Whether the processor has AVX (and the system saves its registers): then the loops move 32 bytes at a time. 0 unknown. */
static int rt_avx;

static int rt_has_avx(void) {
    if (rt_avx == 0) {
        int info[4];
        __cpuid(info, 1);
        int ok = (info[2] & (1 << 27)) && (info[2] & (1 << 28)); /* OSXSAVE and AVX */
        if (ok)
            ok = (_xgetbv(0) & 6) == 6; /* the system saves XMM and YMM */
        rt_avx = ok ? 1 : -1;
    }
    return rt_avx > 0;
}

static void rt_copy_forward(uint8_t *d, const uint8_t *s, size_t n) {
    if (n <= 16) {
        if (n >= 8) {
            uint64_t a = *(const uint64_t *)s, b = *(const uint64_t *)(s + n - 8);
            *(uint64_t *)d = a;
            *(uint64_t *)(d + n - 8) = b;
        } else if (n >= 4) {
            uint32_t a = *(const uint32_t *)s, b = *(const uint32_t *)(s + n - 4);
            *(uint32_t *)d = a;
            *(uint32_t *)(d + n - 4) = b;
        } else if (n) {
            uint8_t a = s[0], b = s[n / 2], c = s[n - 1];
            d[0] = a;
            d[n / 2] = b;
            d[n - 1] = c;
        }
        return;
    }
    if (n <= 64) {
        __m128i a = _mm_loadu_si128((const __m128i *)s);
        __m128i e = _mm_loadu_si128((const __m128i *)(s + n - 16));
        if (n <= 32) { /* only what is asked for is read: past it there may be no memory */
            _mm_storeu_si128((__m128i *)d, a);
            _mm_storeu_si128((__m128i *)(d + n - 16), e);
        } else {
            __m128i b = _mm_loadu_si128((const __m128i *)(s + 16));
            __m128i c = _mm_loadu_si128((const __m128i *)(s + n - 32));
            _mm_storeu_si128((__m128i *)d, a);
            _mm_storeu_si128((__m128i *)(d + 16), b);
            _mm_storeu_si128((__m128i *)(d + n - 32), c);
            _mm_storeu_si128((__m128i *)(d + n - 16), e);
        }
        return;
    }
    /* The last 64 bytes first (loaded before anything is written), then 64 a step from an aligned destination. */
    __m128i t0 = _mm_loadu_si128((const __m128i *)(s + n - 64));
    __m128i t1 = _mm_loadu_si128((const __m128i *)(s + n - 48));
    __m128i t2 = _mm_loadu_si128((const __m128i *)(s + n - 32));
    __m128i t3 = _mm_loadu_si128((const __m128i *)(s + n - 16));
    uint8_t *tail = d + n - 64;
    __m128i head = _mm_loadu_si128((const __m128i *)s);
    size_t skip = 16 - ((uintptr_t)d & 15);
    _mm_storeu_si128((__m128i *)d, head);
    d += skip;
    s += skip;
    n -= skip;
    if (rt_has_avx() && n < RT_STREAM_FROM) {
        for (; n > 64; n -= 64, d += 64, s += 64) {
            __m256i a = _mm256_loadu_si256((const __m256i *)s);
            __m256i b = _mm256_loadu_si256((const __m256i *)(s + 32));
            _mm256_storeu_si256((__m256i *)d, a);
            _mm256_storeu_si256((__m256i *)(d + 32), b);
        }
        _mm256_zeroupper();
    } else if (n >= RT_STREAM_FROM) {
        for (; n > 64; n -= 64, d += 64, s += 64) {
            _mm_stream_si128((__m128i *)d, _mm_loadu_si128((const __m128i *)s));
            _mm_stream_si128((__m128i *)(d + 16), _mm_loadu_si128((const __m128i *)(s + 16)));
            _mm_stream_si128((__m128i *)(d + 32), _mm_loadu_si128((const __m128i *)(s + 32)));
            _mm_stream_si128((__m128i *)(d + 48), _mm_loadu_si128((const __m128i *)(s + 48)));
        }
        _mm_sfence();
    } else {
        for (; n > 64; n -= 64, d += 64, s += 64) {
            __m128i a = _mm_loadu_si128((const __m128i *)s);
            __m128i b = _mm_loadu_si128((const __m128i *)(s + 16));
            __m128i c = _mm_loadu_si128((const __m128i *)(s + 32));
            __m128i e = _mm_loadu_si128((const __m128i *)(s + 48));
            _mm_store_si128((__m128i *)d, a);
            _mm_store_si128((__m128i *)(d + 16), b);
            _mm_store_si128((__m128i *)(d + 32), c);
            _mm_store_si128((__m128i *)(d + 48), e);
        }
    }
    _mm_storeu_si128((__m128i *)tail, t0);
    _mm_storeu_si128((__m128i *)(tail + 16), t1);
    _mm_storeu_si128((__m128i *)(tail + 32), t2);
    _mm_storeu_si128((__m128i *)(tail + 48), t3);
}

/*
 * Overlapping blocks: 16 bytes a step, each loaded before it is stored, in the direction that reads every byte before it is
 * written over (up when the destination is below the source, down when above), then the rest a byte at a time.
 */
static void rt_move_overlapping(uint8_t *d, const uint8_t *s, size_t n) {
    if (d < s) {
        size_t i = 0;
        for (; i + 16 <= n; i += 16)
            _mm_storeu_si128((__m128i *)(d + i), _mm_loadu_si128((const __m128i *)(s + i)));
        for (; i < n; i++)
            d[i] = s[i];
    } else {
        size_t i = n;
        for (; i >= 16; i -= 16)
            _mm_storeu_si128((__m128i *)(d + i - 16), _mm_loadu_si128((const __m128i *)(s + i - 16)));
        while (i > 0) {
            i--;
            d[i] = s[i];
        }
    }
}

void *__cdecl memcpy(void *to, const void *from, size_t count) {
    rt_copy_forward((uint8_t *)to, (const uint8_t *)from, count);
    return to;
}

void *__cdecl memmove(void *to, const void *from, size_t count) {
    uint8_t *d = (uint8_t *)to;
    const uint8_t *s = (const uint8_t *)from;
    if (d < s + count && s < d + count && d != s)
        rt_move_overlapping(d, s, count);
    else
        rt_copy_forward(d, s, count);
    return to;
}

void *__cdecl memset(void *to, int value, size_t count) {
    uint8_t *d = (uint8_t *)to;
    uint64_t byte = (uint8_t)value * 0x0101010101010101ULL;
    if (count <= 16) {
        if (count >= 8) {
            *(uint64_t *)d = byte;
            *(uint64_t *)(d + count - 8) = byte;
        } else if (count >= 4) {
            *(uint32_t *)d = (uint32_t)byte;
            *(uint32_t *)(d + count - 4) = (uint32_t)byte;
        } else if (count) {
            d[0] = d[count / 2] = d[count - 1] = (uint8_t)value;
        }
        return to;
    }
    __m128i v = _mm_set1_epi8((char)value);
    if (count <= 64) {
        _mm_storeu_si128((__m128i *)d, v);
        _mm_storeu_si128((__m128i *)(d + count - 16), v);
        if (count > 32) {
            _mm_storeu_si128((__m128i *)(d + 16), v);
            _mm_storeu_si128((__m128i *)(d + count - 32), v);
        }
        return to;
    }
    uint8_t *end = d + count;
    _mm_storeu_si128((__m128i *)d, v);
    uint8_t *at = (uint8_t *)(((uintptr_t)d + 16) & ~(uintptr_t)15);
    if (rt_has_avx() && count < RT_STREAM_FROM) {
        __m256i w = _mm256_set1_epi8((char)value);
        for (; at + 64 <= end; at += 64) {
            _mm256_store_si256((__m256i *)at, w);
            _mm256_store_si256((__m256i *)(at + 32), w);
        }
        _mm256_zeroupper();
    } else if (count >= RT_STREAM_FROM) {
        for (; at + 64 <= end; at += 64) {
            _mm_stream_si128((__m128i *)at, v);
            _mm_stream_si128((__m128i *)(at + 16), v);
            _mm_stream_si128((__m128i *)(at + 32), v);
            _mm_stream_si128((__m128i *)(at + 48), v);
        }
        _mm_sfence();
    } else {
        for (; at + 64 <= end; at += 64) {
            _mm_store_si128((__m128i *)at, v);
            _mm_store_si128((__m128i *)(at + 16), v);
            _mm_store_si128((__m128i *)(at + 32), v);
            _mm_store_si128((__m128i *)(at + 48), v);
        }
    }
    _mm_storeu_si128((__m128i *)(end - 64), v);
    _mm_storeu_si128((__m128i *)(end - 48), v);
    _mm_storeu_si128((__m128i *)(end - 32), v);
    _mm_storeu_si128((__m128i *)(end - 16), v);
    return to;
}

/* ── Files ── */

#define RT_READ 1
#define RT_WRITE 2
#define RT_TEXT 4
#define RT_CONSOLE 8

typedef struct RtFile {
    HANDLE handle;
    int flags;
    int error;
    SRWLOCK lock;
    uint8_t *buffer;
    size_t capacity;
    size_t start, end;   /* read: what is buffered and not taken yet */
    size_t pending;      /* write: what waits to be written */
    int peeked;          /* text mode: a byte read ahead after '\r' (-1: none) */
} RtFile;

static RtFile rt_standard[3];
static volatile LONG rt_standard_ready;

static void rt_standard_open(void) {
    static SRWLOCK once = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&once);
    if (!rt_standard_ready) {
        DWORD ids[3] = { STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE };
        for (int i = 0; i < 3; i++) {
            RtFile *file = &rt_standard[i];
            InitializeSRWLock(&file->lock);
            file->handle = GetStdHandle(ids[i]);
            file->flags = (i == 0 ? RT_READ : RT_WRITE) | RT_TEXT;
            DWORD mode;
            if (file->handle && file->handle != INVALID_HANDLE_VALUE && GetConsoleMode(file->handle, &mode))
                file->flags |= RT_CONSOLE;
            file->peeked = -1;
        }
        rt_standard_ready = 1;
    }
    ReleaseSRWLockExclusive(&once);
}

static RtFile *rt_std(int which) {
    if (!rt_standard_ready)
        rt_standard_open();
    return &rt_standard[which];
}

#undef stdin
#undef stdout
#undef stderr
#define stdin rt_std(0)
#define stdout rt_std(1)
#define stderr rt_std(2)
#define FILE RtFile

/*
 * A console is written as UTF-16 (WriteConsoleW): what the program wrote is UTF-8, and written as bytes the console
 * would read it in its own code page (850, 1252…) and show `ñandú` as mojibake. Redirected output keeps the UTF-8 bytes.
 */
static int rt_write_console(RtFile *file, const uint8_t *bytes, size_t count) {
    WCHAR wide[4096];
    while (count > 0) {
        int chunk = count > sizeof(wide) / sizeof(wide[0]) ? (int)(sizeof(wide) / sizeof(wide[0])) : (int)count;
        if ((size_t)chunk < count) {
            /* Not in the middle of a sequence: back up to the lead byte that starts after the chunk. */
            int cut = chunk;
            while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
                cut--;
            if (cut > 0)
                chunk = cut;
        }
        int units = MultiByteToWideChar(CP_UTF8, 0, (const char *)bytes, chunk, wide, (int)(sizeof(wide) / sizeof(wide[0])));
        if (units <= 0) {
            DWORD wrote = 0;
            if (!WriteFile(file->handle, bytes, (DWORD)chunk, &wrote, NULL)) {
                file->error = 1;
                return -1;
            }
        }
        const WCHAR *at = wide;
        while (units > 0) {
            DWORD wrote = 0;
            if (!WriteConsoleW(file->handle, at, (DWORD)units, &wrote, NULL) || wrote == 0) {
                file->error = 1;
                return -1;
            }
            at += wrote;
            units -= (int)wrote;
        }
        bytes += chunk;
        count -= (size_t)chunk;
    }
    return 0;
}

/* The length of `bytes` up to its last complete UTF-8 sequence: one cut at the end waits for the rest of its bytes. */
static size_t rt_utf8_complete(const uint8_t *bytes, size_t count) {
    size_t i = count;
    for (int back = 0; back < 4 && i > 0; back++) {
        uint8_t b = bytes[i - 1];
        if ((b & 0xC0) == 0x80) {
            i--;  /* a continuation byte: its lead is before it */
            continue;
        }
        if (b < 0xC0)
            return count;  /* ASCII (or a stray byte): nothing is cut */
        size_t need = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : 2;
        return count - (i - 1) >= need ? count : i - 1;
    }
    return count;
}

static int rt_write_all(RtFile *file, const uint8_t *bytes, size_t count) {
    if (file->flags & RT_CONSOLE)
        return rt_write_console(file, bytes, count);
    while (count > 0) {
        DWORD wrote = 0;
        DWORD chunk = count > 0x40000000 ? 0x40000000 : (DWORD)count;
        if (!WriteFile(file->handle, bytes, chunk, &wrote, NULL) || wrote == 0) {
            file->error = 1;
            return -1;
        }
        bytes += wrote;
        count -= wrote;
    }
    return 0;
}

static int rt_flush_unlocked(RtFile *file) {
    if (file->pending == 0)
        return 0;
    size_t count = file->pending;
    if (file->flags & RT_CONSOLE) {
        /* A UTF-8 sequence cut at the end of the buffer stays for the next write (the console takes whole characters). */
        size_t whole = rt_utf8_complete(file->buffer, count), tail = count - whole;
        int result = rt_write_all(file, file->buffer, whole);
        memmove(file->buffer, file->buffer + whole, tail);
        file->pending = tail;
        return result;
    }
    file->pending = 0;
    return rt_write_all(file, file->buffer, count);
}

/* Before writing: what was read ahead is given back (the position goes back to where reading stopped). */
static void rt_drop_read(RtFile *file) {
    if (file->end > file->start && !(file->flags & RT_CONSOLE)) {
        LARGE_INTEGER back;
        back.QuadPart = -(int64_t)(file->end - file->start);
        SetFilePointerEx(file->handle, back, NULL, FILE_CURRENT);
    }
    file->start = file->end = 0;
}

static int rt_buffer(RtFile *file) {
    if (file->buffer)
        return 1;
    file->capacity = 65536;
    file->buffer = (uint8_t *)rt_malloc(file->capacity);
    return file->buffer != NULL;
}

static void rt_put_unlocked(RtFile *file, const uint8_t *bytes, size_t count) {
    if (!(file->flags & RT_WRITE)) {
        file->error = 1;
        return;
    }
    rt_drop_read(file);
    if (!rt_buffer(file)) {
        rt_write_all(file, bytes, count);
        return;
    }
    if (file->flags & RT_TEXT) {
        for (size_t i = 0; i < count; i++) {
            if (file->pending + 2 > file->capacity)
                rt_flush_unlocked(file);
            if (bytes[i] == '\n')
                file->buffer[file->pending++] = '\r';
            file->buffer[file->pending++] = bytes[i];
        }
    } else if (count >= file->capacity) {
        rt_flush_unlocked(file);
        rt_write_all(file, bytes, count);
    } else {
        if (file->pending + count > file->capacity)
            rt_flush_unlocked(file);
        memcpy(file->buffer + file->pending, bytes, count);
        file->pending += count;
    }
}

/* A console is written at once (what a person reads appears as it is printed); stderr too. */
static void rt_after_write(RtFile *file) {
    if ((file->flags & RT_CONSOLE) || file == &rt_standard[2])
        rt_flush_unlocked(file);
}

static size_t rt_fwrite(const void *bytes, size_t size, size_t count, RtFile *file) {
    if (!file)
        return 0;
    AcquireSRWLockExclusive(&file->lock);
    rt_put_unlocked(file, (const uint8_t *)bytes, size * count);
    rt_after_write(file);
    int failed = file->error;
    ReleaseSRWLockExclusive(&file->lock);
    return failed ? 0 : count;
}

static int rt_fputs(const char *text, RtFile *file) { return rt_fwrite(text, 1, strlen(text), file) ? 0 : -1; }

static int rt_putchar(int c) {
    uint8_t byte = (uint8_t)c;
    return rt_fwrite(&byte, 1, 1, stdout) ? c : -1;
}

static int rt_fputc(int c, RtFile *file) {
    uint8_t byte = (uint8_t)c;
    return rt_fwrite(&byte, 1, 1, file) ? c : -1;
}

static int rt_puts(const char *text) {
    RtFile *out = stdout;
    AcquireSRWLockExclusive(&out->lock);
    rt_put_unlocked(out, (const uint8_t *)text, strlen(text));
    rt_put_unlocked(out, (const uint8_t *)"\n", 1);
    rt_after_write(out);
    ReleaseSRWLockExclusive(&out->lock);
    return 0;
}

static int rt_fflush(RtFile *file) {
    if (!file) {
        if (rt_standard_ready) {
            rt_fflush(&rt_standard[1]);
            rt_fflush(&rt_standard[2]);
        }
        return 0;
    }
    AcquireSRWLockExclusive(&file->lock);
    int result = rt_flush_unlocked(file);
    ReleaseSRWLockExclusive(&file->lock);
    return result;
}

static int rt_fill(RtFile *file) {
    if (!rt_buffer(file))
        return 0;
    DWORD read = 0;
    if (!ReadFile(file->handle, file->buffer, (DWORD)file->capacity, &read, NULL)) {
        if (GetLastError() != ERROR_BROKEN_PIPE)
            file->error = 1;
        read = 0;
    }
    file->start = 0;
    file->end = read;
    return read > 0;
}

/* One byte (text mode: "\r\n" is "\n"), or -1 at the end. */
static int rt_getc_unlocked(RtFile *file) {
    int c;
    if (file->peeked >= 0) {
        c = file->peeked;
        file->peeked = -1;
        return c;
    }
    if (file->start == file->end && !rt_fill(file))
        return -1;
    c = file->buffer[file->start++];
    if (c == '\r' && (file->flags & RT_TEXT)) {
        int next = file->start < file->end || rt_fill(file) ? file->buffer[file->start++] : -1;
        if (next == '\n')
            return '\n';
        file->peeked = next;
    }
    return c;
}

static size_t rt_fread(void *bytes, size_t size, size_t count, RtFile *file) {
    if (!file || !(file->flags & RT_READ))
        return 0;
    AcquireSRWLockExclusive(&file->lock);
    rt_flush_unlocked(file);
    uint8_t *to = (uint8_t *)bytes;
    size_t wanted = size * count, got = 0;
    if (file->flags & RT_TEXT) {
        while (got < wanted) {
            int c = rt_getc_unlocked(file);
            if (c < 0)
                break;
            to[got++] = (uint8_t)c;
        }
    } else {
        while (got < wanted) {
            if (file->start < file->end) {
                size_t take = file->end - file->start < wanted - got ? file->end - file->start : wanted - got;
                memcpy(to + got, file->buffer + file->start, take);
                file->start += take;
                got += take;
            } else if (wanted - got >= 65536) {
                DWORD read = 0;
                DWORD chunk = wanted - got > 0x40000000 ? 0x40000000 : (DWORD)(wanted - got);
                if (!ReadFile(file->handle, to + got, chunk, &read, NULL) || read == 0)
                    break;
                got += read;
            } else if (!rt_fill(file)) {
                break;
            }
        }
    }
    ReleaseSRWLockExclusive(&file->lock);
    return size ? got / size : 0;
}

static int rt_getchar(void) {
    RtFile *in = stdin;
    if (rt_standard_ready)
        rt_fflush(&rt_standard[1]);
    AcquireSRWLockExclusive(&in->lock);
    int c = rt_getc_unlocked(in);
    ReleaseSRWLockExclusive(&in->lock);
    return c;
}

#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
static RtFile *rt_wfopen(const wchar_t *name, const wchar_t *mode) {
    int read = mode[0] == L'r' || mode[1] == L'+' || mode[2] == L'+';
    int write = mode[0] != L'r' || mode[1] == L'+' || mode[2] == L'+';
    DWORD access = (read ? GENERIC_READ : 0) | (mode[0] == L'a' ? FILE_APPEND_DATA : write ? GENERIC_WRITE : 0);
    DWORD disposition = mode[0] == L'r' ? OPEN_EXISTING : mode[0] == L'w' ? CREATE_ALWAYS : OPEN_ALWAYS;
    HANDLE handle = CreateFileW(name, access, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, disposition, FILE_ATTRIBUTE_NORMAL, NULL);
    if (handle == INVALID_HANDLE_VALUE)
        return NULL;
    RtFile *file = (RtFile *)rt_calloc(1, sizeof(RtFile));
    if (!file) {
        CloseHandle(handle);
        return NULL;
    }
    InitializeSRWLock(&file->lock);
    file->handle = handle;
    file->flags = (read ? RT_READ : 0) | (write ? RT_WRITE : 0);
    file->peeked = -1;
    return file;
}

static int rt_fclose(RtFile *file) {
    if (!file)
        return -1;
    int result = rt_flush_unlocked(file);
    if (!CloseHandle(file->handle))
        result = -1;
    rt_free(file->buffer);
    rt_free(file);
    return result;
}

static int64_t rt_ftelli64(RtFile *file) {
    LARGE_INTEGER zero, at;
    zero.QuadPart = 0;
    if (!SetFilePointerEx(file->handle, zero, &at, FILE_CURRENT))
        return -1;
    return at.QuadPart + (int64_t)file->pending - (int64_t)(file->end - file->start);
}

static int rt_fseeki64(RtFile *file, int64_t offset, int origin) {
    AcquireSRWLockExclusive(&file->lock);
    if (origin == SEEK_CUR)
        offset += rt_ftelli64(file);
    rt_flush_unlocked(file);
    file->start = file->end = 0;
    file->peeked = -1;
    LARGE_INTEGER to;
    to.QuadPart = offset;
    BOOL moved = SetFilePointerEx(file->handle, to, NULL, origin == SEEK_END ? FILE_END : FILE_BEGIN);
    ReleaseSRWLockExclusive(&file->lock);
    return moved ? 0 : -1;
}

static int rt_fseek(RtFile *file, long offset, int origin) { return rt_fseeki64(file, offset, origin); }

static int rt_ferror(RtFile *file) { return file->error; }

/* _wsystem: the line through cmd.exe /c, waited for: its exit code. */
static int rt_wsystem(const wchar_t *line) {
    static const wchar_t prefix[] = L"cmd.exe /c ";
    size_t length = wcslen(line);
    wchar_t *command = (wchar_t *)rt_malloc((length + 16) * sizeof(wchar_t));
    if (!command)
        return -1;
    rt_wcscpy(command, prefix);
    rt_wcscpy(command + (sizeof prefix / sizeof(wchar_t) - 1), line);
    STARTUPINFOW startup;
    PROCESS_INFORMATION process;
    memset(&startup, 0, sizeof startup);
    startup.cb = sizeof startup;
    int code = -1;
    if (CreateProcessW(NULL, command, NULL, NULL, TRUE, 0, NULL, NULL, &startup, &process)) {
        WaitForSingleObject(process.hProcess, INFINITE);
        DWORD exit;
        if (GetExitCodeProcess(process.hProcess, &exit))
            code = (int)exit;
        CloseHandle(process.hProcess);
        CloseHandle(process.hThread);
    }
    rt_free(command);
    return code;
}

#pragma optimize("", on)
/* ── Numbers as text ── */

/* An unsigned big integer, 32 bits a word, least significant first (enough for 800 digits times 2^1075, or 10^1130). */
typedef struct {
    uint32_t w[160];
    int n;
} RtBig;

static void big_set(RtBig *b, uint64_t value) {
    b->n = 0;
    while (value) {
        b->w[b->n++] = (uint32_t)value;
        value >>= 32;
    }
}

static void big_mul_small(RtBig *b, uint32_t factor) {
    uint64_t carry = 0;
    for (int i = 0; i < b->n; i++) {
        uint64_t t = (uint64_t)b->w[i] * factor + carry;
        b->w[i] = (uint32_t)t;
        carry = t >> 32;
    }
    if (carry)
        b->w[b->n++] = (uint32_t)carry;
}

static void big_add_small(RtBig *b, uint32_t value) {
    uint64_t carry = value;
    for (int i = 0; i < b->n && carry; i++) {
        uint64_t t = (uint64_t)b->w[i] + carry;
        b->w[i] = (uint32_t)t;
        carry = t >> 32;
    }
    if (carry)
        b->w[b->n++] = (uint32_t)carry;
}

static void big_mul_pow10(RtBig *b, int count) {
    static const uint32_t powers[10] = { 1, 10, 100, 1000, 10000, 100000, 1000000, 10000000, 100000000, 1000000000 };
    while (count >= 9) {
        big_mul_small(b, 1000000000u);
        count -= 9;
    }
    if (count > 0)
        big_mul_small(b, powers[count]);
}

static void big_shift_left(RtBig *b, int bits) {
    if (b->n == 0 || bits <= 0)
        return;
    int words = bits / 32, rest = bits % 32;
    if (rest) {
        uint32_t carry = 0;
        for (int i = 0; i < b->n; i++) {
            uint32_t w = b->w[i];
            b->w[i] = w << rest | carry;
            carry = w >> (32 - rest);
        }
        if (carry)
            b->w[b->n++] = carry;
    }
    if (words) {
        for (int i = b->n - 1; i >= 0; i--)
            b->w[i + words] = b->w[i];
        for (int i = 0; i < words; i++)
            b->w[i] = 0;
        b->n += words;
    }
}

static int big_compare(const RtBig *a, const RtBig *b) {
    if (a->n != b->n)
        return a->n < b->n ? -1 : 1;
    for (int i = a->n - 1; i >= 0; i--)
        if (a->w[i] != b->w[i])
            return a->w[i] < b->w[i] ? -1 : 1;
    return 0;
}

/* a -= b (a >= b). */
static void big_sub(RtBig *a, const RtBig *b) {
    int64_t borrow = 0;
    for (int i = 0; i < a->n; i++) {
        int64_t t = (int64_t)a->w[i] - (i < b->n ? b->w[i] : 0) - borrow;
        borrow = t < 0;
        a->w[i] = (uint32_t)(t + (borrow << 32));
    }
    while (a->n > 0 && a->w[a->n - 1] == 0)
        a->n--;
}

/*
 * The first `count` significant decimal digits of v (> 0, finite), correctly rounded (ties to even), and the power of
 * ten of the first one: v ≈ 0.d1d2… × 10^(exponent + 1). The exact value is m × 2^e: digits come from R / S scaled so that
 * 1 <= R / S < 10, one per step (Steele and White's method, with big integers).
 */
static void rt_digits(double v, int count, char *digits, int *exponent) {
    uint64_t bits;
    memcpy(&bits, &v, 8);
    int biased = (int)(bits >> 52 & 0x7FF);
    uint64_t m = bits & ((1ULL << 52) - 1);
    if (biased)
        m |= 1ULL << 52;
    else
        biased = 1;
    int e = biased - 1075;
    RtBig r, s, scaled;
    big_set(&r, m);
    big_set(&s, 1);
    if (e > 0)
        big_shift_left(&r, e);
    else
        big_shift_left(&s, -e);
    unsigned long top;
    _BitScanReverse64(&top, m);
    int msb = (int)top + e;
    int k = msb >= 0 ? (int)(((int64_t)msb * 78913) >> 18) : -(int)(((int64_t)-msb * 78913 + (1 << 18) - 1) >> 18);
    if (k >= 0)
        big_mul_pow10(&s, k);
    else
        big_mul_pow10(&r, -k);
    if (big_compare(&r, &s) < 0) {
        big_mul_small(&r, 10);
        k--;
    }
    for (;;) {
        scaled = s;
        big_mul_small(&scaled, 10);
        if (big_compare(&r, &scaled) < 0)
            break;
        s = scaled;
        k++;
    }
    *exponent = k;
    for (int i = 0; i < count; i++) {
        int d = 0;
        while (big_compare(&r, &s) >= 0) {
            big_sub(&r, &s);
            d++;
        }
        digits[i] = (char)('0' + d);
        big_mul_small(&r, 10);
    }
    /* r is the rest times 10: against 5 × s, half a unit of the last digit. */
    scaled = s;
    big_mul_small(&scaled, 5);
    int c = big_compare(&r, &scaled);
    if (c > 0 || (c == 0 && (digits[count - 1] - '0') % 2 == 1)) {
        int i = count - 1;
        while (i >= 0 && digits[i] == '9')
            digits[i--] = '0';
        if (i >= 0) {
            digits[i]++;
        } else {
            digits[0] = '1';
            (*exponent)++;
        }
    }
}

/* "nan", "inf" and "-inf" as the C library wrote them; 0 when v is a number. */
static int rt_special(char *out, double v) {
    if (v != v) {
        uint64_t bits;
        memcpy(&bits, &v, 8);
        rt_strcpy(out, bits >> 63 ? "-nan(ind)" : "nan");
        return (int)strlen(out);
    }
    if (v > 1.7976931348623157e308 || v < -1.7976931348623157e308) {
        rt_strcpy(out, v > 0 ? "inf" : "-inf");
        return (int)strlen(out);
    }
    return 0;
}

/* printf's %.<precision>g. */
static int rt_format_g(char *out, double v, int precision) {
    int n = rt_special(out, v);
    if (n)
        return n;
    char *at = out;
    uint64_t bits;
    memcpy(&bits, &v, 8);
    if (bits >> 63) {
        *at++ = '-';
        v = -v;
    }
    if (precision <= 0)
        precision = 1;
    if (precision > 40)
        precision = 40;
    if (v == 0) {
        *at++ = '0';
        *at = 0;
        return (int)(at - out);
    }
    char digits[41];
    int x;
    rt_digits(v, precision, digits, &x);
    int last = precision;
    while (last > 1 && digits[last - 1] == '0')
        last--;
    if (x < -4 || x >= precision) {
        *at++ = digits[0];
        if (last > 1) {
            *at++ = '.';
            for (int i = 1; i < last; i++)
                *at++ = digits[i];
        }
        *at++ = 'e';
        *at++ = x < 0 ? '-' : '+';
        int ex = x < 0 ? -x : x;
        char exponent[8];
        int en = 0;
        do {
            exponent[en++] = (char)('0' + ex % 10);
            ex /= 10;
        } while (ex);
        while (en < 2)
            exponent[en++] = '0';
        while (en)
            *at++ = exponent[--en];
    } else if (x >= 0) {
        for (int i = 0; i <= x; i++)
            *at++ = i < last ? digits[i] : '0';
        if (last > x + 1) {
            *at++ = '.';
            for (int i = x + 1; i < last; i++)
                *at++ = digits[i];
        }
    } else {
        *at++ = '0';
        *at++ = '.';
        for (int i = -1; i > x; i--)
            *at++ = '0';
        for (int i = 0; i < last; i++)
            *at++ = digits[i];
    }
    *at = 0;
    return (int)(at - out);
}

/* printf's %.<decimals>f. */
static int rt_format_f(char *out, double v, int decimals) {
    int n = rt_special(out, v);
    if (n)
        return n;
    char *at = out;
    if (v < 0) {
        *at++ = '-';
        v = -v;
    }
    if (decimals > 30)
        decimals = 30;
    char digits[400];
    int x = 0, count = 0;
    if (v != 0) {
        /* The exponent from 20 digits (rounding to fewer could carry into the next power of ten). */
        rt_digits(v, 20, digits, &x);
        count = x + 1 + decimals;
        if (count == 0) {
            /* Below the last decimal: it rounds to one unit of it when above half of one (ties to even: 0). */
            int up = digits[0] > '5';
            for (int i = 1; i < 20 && digits[0] == '5' && !up; i++)
                up = digits[i] != '0';
            if (up) {
                *at++ = '0';
                if (decimals) {
                    *at++ = '.';
                    for (int i = 1; i < decimals; i++)
                        *at++ = '0';
                }
                *at++ = '1';
                *at = 0;
                return (int)(at - out);
            }
        }
        if (count > 0 && count < 390)
            rt_digits(v, count, digits, &x);
        if (count > 0 && x + 1 + decimals > count) /* rounding carried into a new digit */
            count++, digits[count - 1] = '0';
    }
    if (count <= 0) {
        *at++ = '0';
        if (decimals) {
            *at++ = '.';
            for (int i = 0; i < decimals; i++)
                *at++ = '0';
        }
        *at = 0;
        return (int)(at - out);
    }
    if (x < 0) {
        *at++ = '0';
    } else {
        for (int i = 0; i <= x; i++)
            *at++ = digits[i];
    }
    if (decimals) {
        *at++ = '.';
        for (int i = 0; i < decimals; i++) {
            int index = x + 1 + i;
            *at++ = index < 0 ? '0' : digits[index];
        }
    }
    *at = 0;
    return (int)(at - out);
}

#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
/* What the runtime's printf calls take: %d %u %x %lld %llu %llx %zu %s %ls %c %p, a width with 0 padding, %.Ng and %.Nf. */
static int rt_vformat(char *out, size_t capacity, const char *format, va_list arguments) {
    size_t length = 0;
#define RT_PUT(ch) do { if (length + 1 < capacity) out[length] = (ch); length++; } while (0)
    for (const char *f = format; *f; f++) {
        if (*f != '%') {
            RT_PUT(*f);
            continue;
        }
        f++;
        int zero = 0, width = 0, precision = -1, longs = 0, size = 0;
        if (*f == '%') {
            RT_PUT('%');
            continue;
        }
        while (*f == '0' || *f == '-' || *f == '+' || *f == ' ') {
            if (*f == '0')
                zero = 1;
            f++;
        }
        while (*f >= '0' && *f <= '9')
            width = width * 10 + (*f++ - '0');
        if (*f == '.') {
            f++;
            precision = 0;
            while (*f >= '0' && *f <= '9')
                precision = precision * 10 + (*f++ - '0');
        }
        while (*f == 'l' || *f == 'z' || *f == 'h') {
            if (*f == 'l')
                longs++;
            if (*f == 'z')
                size = 1;
            f++;
        }
        char text[512];
        int n = 0;
        const char *piece = text;
        switch (*f) {
        case 'd':
        case 'i':
        case 'u':
        case 'x':
        case 'X':
        case 'p': {
            uint64_t value;
            int negative = 0;
            if (*f == 'p')
                value = (uint64_t)(uintptr_t)va_arg(arguments, void *);
            else if (longs >= 2 || size)
                value = va_arg(arguments, uint64_t);
            else if (*f == 'd' || *f == 'i')
                value = (uint64_t)(int64_t)va_arg(arguments, int);
            else
                value = va_arg(arguments, unsigned int);
            if ((*f == 'd' || *f == 'i') && (int64_t)value < 0) {
                negative = 1;
                value = (uint64_t)-(int64_t)value;
            }
            int base = *f == 'x' || *f == 'X' || *f == 'p' ? 16 : 10;
            const char *letters = *f == 'X' ? "0123456789ABCDEF" : "0123456789abcdef";
            char reversed[24];
            int rn = 0;
            do {
                reversed[rn++] = letters[value % (uint64_t)base];
                value /= (uint64_t)base;
            } while (value);
            if (*f == 'p')
                while (rn < 16)
                    reversed[rn++] = '0';
            if (negative)
                text[n++] = '-';
            while (zero && n + rn < width)
                text[n++] = '0';
            while (rn)
                text[n++] = reversed[--rn];
            break;
        }
        case 'c':
            text[n++] = (char)va_arg(arguments, int);
            break;
        case 's':
            if (longs) {
                const wchar_t *wide = va_arg(arguments, const wchar_t *);
                n = wide ? WideCharToMultiByte(CP_ACP, 0, wide, -1, text, sizeof text, NULL, NULL) - 1 : 0;
                if (n < 0)
                    n = 0;
            } else {
                piece = va_arg(arguments, const char *);
                if (!piece)
                    piece = "(null)";
                n = (int)strlen(piece);
            }
            break;
        case 'g':
        case 'G':
            n = rt_format_g(text, va_arg(arguments, double), precision < 0 ? 6 : precision);
            break;
        case 'f':
        case 'F':
            n = rt_format_f(text, va_arg(arguments, double), precision < 0 ? 6 : precision);
            break;
        default:
            RT_PUT('%');
            RT_PUT(*f);
            continue;
        }
        for (int pad = n; pad < width; pad++)
            RT_PUT(' ');
        for (int i = 0; i < n; i++)
            RT_PUT(piece[i]);
    }
    if (capacity)
        out[length < capacity ? length : capacity - 1] = 0;
    return (int)length;
#undef RT_PUT
}

static int rt_snprintf(char *out, size_t capacity, const char *format, ...) {
    va_list arguments;
    va_start(arguments, format);
    int n = rt_vformat(out, capacity, format, arguments);
    va_end(arguments);
    return n;
}

static int rt_vfprintf(RtFile *file, const char *format, va_list arguments) {
    char line[1024];
    va_list copy;
    va_copy(copy, arguments);
    int n = rt_vformat(line, sizeof line, format, arguments);
    if (n < (int)sizeof line) {
        rt_fwrite(line, 1, (size_t)n, file);
    } else {
        char *large = (char *)rt_malloc((size_t)n + 1);
        if (large) {
            rt_vformat(large, (size_t)n + 1, format, copy);
            rt_fwrite(large, 1, (size_t)n, file);
            rt_free(large);
        }
    }
    va_end(copy);
    return n;
}

static int rt_fprintf(RtFile *file, const char *format, ...) {
    va_list arguments;
    va_start(arguments, format);
    int n = rt_vfprintf(file, format, arguments);
    va_end(arguments);
    return n;
}

static int rt_printf(const char *format, ...) {
    va_list arguments;
    va_start(arguments, format);
    int n = rt_vfprintf(stdout, format, arguments);
    va_end(arguments);
    return n;
}

/* ── Text to a double, correctly rounded ── */

static double rt_from_parts(uint64_t mantissa, int exponent2) {
    /* mantissa × 2^exponent2, mantissa < 2^53 (a normal or subnormal double, exactly). */
    uint64_t bits;
    if (mantissa >= (1ULL << 52)) {
        int biased = exponent2 + 1075;
        bits = (uint64_t)biased << 52 | (mantissa & ((1ULL << 52) - 1));
    } else {
        bits = mantissa;
    }
    double value;
    memcpy(&value, &bits, 8);
    return value;
}

static double rt_strtod(const char *text, char **end) {
    const char *at = text;
    while (*at == ' ' || *at == '\t' || *at == '\n' || *at == '\r')
        at++;
    int negative = 0;
    if (*at == '+' || *at == '-')
        negative = *at++ == '-';
    double sign = negative ? -1.0 : 1.0;
    char lower[9];
    for (int i = 0; i < 8; i++)
        lower[i] = (char)(at[i] >= 'A' && at[i] <= 'Z' ? at[i] + 32 : at[i]);
    lower[8] = 0;
    if (lower[0] == 'i' && lower[1] == 'n' && lower[2] == 'f') {
        int full = lower[3] == 'i' && lower[4] == 'n' && lower[5] == 'i' && lower[6] == 't' && lower[7] == 'y';
        if (end)
            *end = (char *)(at + (full ? 8 : 3));
        uint64_t infinity = 0x7FF0000000000000ULL;
        double v;
        memcpy(&v, &infinity, 8);
        return sign * v;
    }
    if (lower[0] == 'n' && lower[1] == 'a' && lower[2] == 'n') {
        if (end)
            *end = (char *)(at + 3);
        uint64_t nan = 0x7FF8000000000000ULL;
        double v;
        memcpy(&v, &nan, 8);
        return v;
    }
    /* Significant digits (at most 800; past them only whether any is not zero): value = 0.d1d2… × 10^decimal. */
    char digits[800];
    int count = 0, any = 0, sticky = 0, point = 0;
    int64_t decimal = 0;
    for (;; at++) {
        if (*at == '.') {
            if (point)
                break;
            point = 1;
            continue;
        }
        if (*at < '0' || *at > '9')
            break;
        any = 1;
        if (*at == '0' && count == 0) {
            if (point)
                decimal--;
            continue;
        }
        if (count < (int)sizeof digits)
            digits[count++] = *at;
        else if (*at != '0')
            sticky = 1;
        if (!point)
            decimal++;
    }
    if (!any) {
        if (end)
            *end = (char *)text;
        return 0;
    }
    int64_t exponent10 = 0;
    if (*at == 'e' || *at == 'E') {
        const char *e = at + 1;
        int eneg = 0;
        if (*e == '+' || *e == '-')
            eneg = *e++ == '-';
        if (*e >= '0' && *e <= '9') {
            int64_t value = 0;
            while (*e >= '0' && *e <= '9') {
                if (value < 100000)
                    value = value * 10 + (*e - '0');
                e++;
            }
            exponent10 = eneg ? -value : value;
            at = e;
        }
    }
    if (end)
        *end = (char *)at;
    while (count > 0 && digits[count - 1] == '0' && !sticky)
        count--;
    if (count == 0)
        return sign * 0.0;
    decimal += exponent10;
    if (decimal > 310)
        return sign * rt_from_parts(0, 0) + sign * 1e308 * 10.0;
    if (decimal < -330)
        return sign * 0.0;
    /* As an integer D × 10^(decimal - count). */
    int64_t scale = decimal - count;
    if (count <= 19 && !sticky) {
        uint64_t d = 0;
        for (int i = 0; i < count; i++)
            d = d * 10 + (uint64_t)(digits[i] - '0');
        static const double exact[23] = { 1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15,
            1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22 };
        if (d < (1ULL << 53) && scale >= -22 && scale <= 22)
            return sign * (scale >= 0 ? (double)d * exact[scale] : (double)d / exact[-scale]);
    }
    /* A first guess, then corrected by comparing against midpoints exactly. */
    double guess = 0;
    for (int i = 0; i < count && i < 19; i++)
        guess = guess * 10 + (digits[i] - '0');
    int64_t guess_scale = scale + (count > 19 ? count - 19 : 0);
    /* Scaled by 10^guess_scale in steps of at most 10^200 (no step overflows; the guess is within a few units). */
    for (int64_t left = guess_scale; left != 0 && guess != 0;) {
        int64_t step = left > 200 ? 200 : left < -200 ? -200 : left;
        double p = 1, base = 10;
        for (int64_t k = step < 0 ? -step : step; k; k >>= 1) {
            if (k & 1)
                p *= base;
            base *= base;
        }
        guess = step > 0 ? guess * p : guess / p;
        left -= step;
    }
    RtBig exact_value;
    exact_value.n = 0;
    for (int i = 0; i < count; i++) {
        big_mul_small(&exact_value, 10);
        if (exact_value.n == 0)
            big_set(&exact_value, (uint64_t)(digits[i] - '0'));
        else
            big_add_small(&exact_value, (uint32_t)(digits[i] - '0'));
    }
    for (int step = 0; step < 200; step++) {
        uint64_t bits;
        memcpy(&bits, &guess, 8);
        if ((bits & 0x7FF0000000000000ULL) == 0x7FF0000000000000ULL) {
            bits = 0x7FEFFFFFFFFFFFFFULL; /* past the largest: start from it */
            memcpy(&guess, &bits, 8);
        }
        int biased = (int)(bits >> 52 & 0x7FF);
        uint64_t m = bits & ((1ULL << 52) - 1);
        if (biased)
            m |= 1ULL << 52;
        else
            biased = 1;
        int e = biased - 1075;
        /* Compare D × 10^scale with the midpoints (2m ± 1) × 2^(e - 1). */
        RtBig left = exact_value, up, down;
        big_set(&up, 2 * m + 1);
        big_set(&down, m ? 2 * m - 1 : 0);
        if (scale >= 0)
            big_mul_pow10(&left, (int)scale);
        else {
            big_mul_pow10(&up, (int)-scale);
            big_mul_pow10(&down, (int)-scale);
        }
        if (e - 1 >= 0) {
            big_shift_left(&up, e - 1);
            big_shift_left(&down, e - 1);
        } else {
            big_shift_left(&left, 1 - e);
        }
        int above = big_compare(&left, &up);
        if (above > 0 || (above == 0 && sticky)) {
            if (bits == 0x7FEFFFFFFFFFFFFFULL)
                return sign * 1e308 * 10.0;
            bits++;
            memcpy(&guess, &bits, 8);
            continue;
        }
        if (above == 0) {
            if (m & 1) {
                bits++;
                memcpy(&guess, &bits, 8);
            }
            break;
        }
        int below = m ? big_compare(&left, &down) : 1;
        if (below < 0) {
            bits--;
            memcpy(&guess, &bits, 8);
            continue;
        }
        if (below == 0 && !sticky && (m & 1)) {
            bits--;
            memcpy(&guess, &bits, 8);
        }
        break;
    }
    (void)rt_from_parts;
    return sign * guess;
}

#pragma optimize("", on)
/* ── Math ── */

static HMODULE rt_ucrt;

static FARPROC rt_math(const char *name) {
    if (!rt_ucrt)
        rt_ucrt = LoadLibraryA("ucrtbase.dll");
    FARPROC found = rt_ucrt ? GetProcAddress(rt_ucrt, name) : NULL;
    if (!found) {
        rt_fprintf(stderr, "larva: %s is not in ucrtbase.dll\n", name);
        ExitProcess(102);
    }
    return found;
}

#define RT_MATH1(name)                                                         \
    static double(__cdecl *rt_##name)(double);                                 \
    double __cdecl name(double x) {                                            \
        if (!rt_##name)                                                        \
            rt_##name = (double(__cdecl *)(double))rt_math(#name);              \
        return rt_##name(x);                                                   \
    }
#define RT_MATH2(name)                                                         \
    static double(__cdecl *rt_##name)(double, double);                         \
    double __cdecl name(double x, double y) {                                  \
        if (!rt_##name)                                                        \
            rt_##name = (double(__cdecl *)(double, double))rt_math(#name);      \
        return rt_##name(x, y);                                                \
    }
RT_MATH1(sin)
RT_MATH1(cos)
RT_MATH1(tan)
RT_MATH1(asin)
RT_MATH1(acos)
RT_MATH1(atan)
RT_MATH1(exp)
RT_MATH1(log)
RT_MATH1(log10)
RT_MATH2(atan2)
RT_MATH2(pow)
RT_MATH2(fmod)

double __cdecl sqrt(double x) { return _mm_cvtsd_f64(_mm_sqrt_sd(_mm_set_sd(x), _mm_set_sd(x))); }

double __cdecl floor(double x) {
    if (!(x == x) || x >= 4503599627370496.0 || x <= -4503599627370496.0 || x == 0)
        return x;
    double t = (double)(int64_t)x;
    if (t > x)
        t -= 1.0;
    return t;
}

double __cdecl ceil(double x) {
    if (!(x == x) || x >= 4503599627370496.0 || x <= -4503599627370496.0 || x == 0)
        return x;
    double t = (double)(int64_t)x;
    if (t < x)
        t += 1.0;
    if (t == 0 && x < 0)
        return -0.0;
    return t;
}

/* The f32 forms: LLVM calls them for `(f32)floor((f64)x)` and the like (Math.Floor<f32>). Exact through f64. */
float __cdecl sqrtf(float x) { return _mm_cvtss_f32(_mm_sqrt_ss(_mm_set_ss(x))); }
float __cdecl floorf(float x) { return (float)floor((double)x); }
float __cdecl ceilf(float x) { return (float)ceil((double)x); }

/* ── Exit ── */

static void rt_exit(int code) {
    rt_fflush(NULL);
    ExitProcess((UINT)code);
}

static void rt_abort(void) { rt_exit(3); }

/* The names the runtime uses (the C library's) mean the functions above from here on. */
#define malloc rt_malloc
#define calloc rt_calloc
#define realloc rt_realloc
#define free rt_free
#define _aligned_malloc rt_aligned_malloc
#define _aligned_free rt_aligned_free
#define strcpy rt_strcpy
#define strcmp rt_strcmp
#define wcscpy rt_wcscpy
#define wcscmp rt_wcscmp
#define qsort rt_qsort
#define _strtoi64 rt_strtoi64
#define atoll rt_atoll
#define getenv rt_getenv
#define time(out) rt_time(out)
#define clock rt_clock
#define fwrite rt_fwrite
#define fputs rt_fputs
#define putchar rt_putchar
#define fputc rt_fputc
#define puts rt_puts
#define fflush rt_fflush
#define fread rt_fread
#define getchar rt_getchar
#define _wfopen rt_wfopen
#define fclose rt_fclose
#define _ftelli64 rt_ftelli64
#define _fseeki64 rt_fseeki64
#define fseek rt_fseek
#define ferror rt_ferror
#define _wsystem rt_wsystem
#define snprintf rt_snprintf
#define fprintf rt_fprintf
#define printf rt_printf
#define strtod rt_strtod
#define abort rt_abort
#define _Exit rt_exit
#undef larva_exit
#define larva_exit(code) rt_exit(code)
#endif

/* Built as larva_rt.dll / liblarva_rt.so (LARVA_SHARED_RUNTIME) the runtime is shared by a program and its Larva libraries. */
#if defined(LARVA_SHARED_RUNTIME) && !defined(_WIN32)
#define LARVA_API __attribute__((visibility("default")))
#elif defined(LARVA_SHARED_RUNTIME)
#define LARVA_API __declspec(dllexport)
/* What compiled Larva code needs from a C library, so programs and Larva DLLs link none: SEH and memory copies. */
#pragma comment(linker, "/EXPORT:__C_specific_handler")
#pragma comment(linker, "/EXPORT:memcpy")
#pragma comment(linker, "/EXPORT:memmove")
#pragma comment(linker, "/EXPORT:memset")
#pragma comment(linker, "/EXPORT:memcmp")
/* The math functions LLVM calls for its intrinsics (llvm.floor, frem…) when the processor has no instruction for them
   (`cpu: generic` has no roundsd): a closed-world program finds them in its own runtime, a program on this one here. */
#pragma comment(linker, "/EXPORT:floor")
#pragma comment(linker, "/EXPORT:ceil")
#pragma comment(linker, "/EXPORT:floorf")
#pragma comment(linker, "/EXPORT:ceilf")
#pragma comment(linker, "/EXPORT:sqrt")
#pragma comment(linker, "/EXPORT:sqrtf")
#pragma comment(linker, "/EXPORT:trunc")
#pragma comment(linker, "/EXPORT:round")
#pragma comment(linker, "/EXPORT:fmod")
#pragma comment(linker, "/EXPORT:fmodf")
#pragma comment(linker, "/EXPORT:sin")
#pragma comment(linker, "/EXPORT:cos")
#pragma comment(linker, "/EXPORT:tan")
#pragma comment(linker, "/EXPORT:asin")
#pragma comment(linker, "/EXPORT:acos")
#pragma comment(linker, "/EXPORT:atan")
#pragma comment(linker, "/EXPORT:atan2")
#pragma comment(linker, "/EXPORT:exp")
#pragma comment(linker, "/EXPORT:log")
#pragma comment(linker, "/EXPORT:log10")
#pragma comment(linker, "/EXPORT:pow")
#else
#define LARVA_API
#endif

#define LARVA_EXCEPTION 0xE04C5641u
#define GC_HEADER 16

typedef enum {
    KIND_HEAP = 1, KIND_GC = 2,
    KIND_ROOT = 3,     /* a global's cell: always scanned, never collected */
    KIND_PAYLOAD = 4,  /* an exception in flight: scanned, kept until its handler frees it */
} Kind;

/*
 * A gc object's type, as compiled code describes it (a constant the back end emits per concrete type): its payload's
 * size, and where it holds handles (`gc` references) and owned heap cells (`box`). An array's descriptor is its element's:
 * `size` is the array header (the length and padding), `stride` the element's size, the offsets within each element.
 * Objects the runtime makes for code that gives no type are CONSERVATIVE: every word may be a handle (they never move).
 */
typedef struct LarvaType {
    uint32_t size;
    uint32_t stride;
    uint32_t flags;
    uint16_t handles;     /* how many handle offsets, first in `offsets` */
    uint16_t cells;       /* how many box offsets, after them */
    uint32_t offsets[];
} LarvaType;

#define TYPE_ARRAY 1
#define TYPE_CONSERVATIVE 2
#define TYPE_LEAF 4
/* An object whose last field is an array kept in place: `size` reaches the elements (the length is the 8 bytes before),
   `stride` is theirs; the handles are the fields' (the elements hold none). */
#define TYPE_TRAILING 8

/*
 * The 16-byte header before every gc object's payload: its type, a reference count (reference-counting mode), and four
 * bytes compiled code knows: mark, flags, domain and age (the byte just before the payload, which the write barrier reads).
 */
typedef struct {
    const LarvaType *type;
    int32_t refcount;
    int8_t mark;
    uint8_t flags;
    int8_t domain;    /* the GC domain the object belongs to (0: the program's; bits 8..15 of its type's flags); SLOT_FREE for a free slot */
    uint8_t age;      /* AGE_YOUNG (in the nursery), AGE_OLD or AGE_REMEMBERED */
} GcHeader;

/* A large object (made by the runtime, outside the chunks and the nursery): its block starts with this, then the header. */
#define FLAG_LARGE 1
/* Listed in `carded` (its dirty cards are scanned at the next minor collection). */
#define FLAG_CARDED 2
#define FLAG_FINALIZER 4   /* has an entry in `finalizers` */
#define FLAG_REGION 8      /* belongs to an open arena region (an entry in `region_of`) */
#define FLAG_PINNED 16     /* in the nursery and pointed at ambiguously: stays where it is */
#define FLAG_FORWARDED 32  /* copied out of the nursery: the type word is the copy (bit 0 set), the count the payload size */
#define FLAG_CUSTOM 64     /* the memory came from the program's own collector */
#define DOMAIN_UNCOUNTED 0x40  /* in the domain byte: retain and release skip the object (a domain without counting, in a mixed program) */

typedef struct {
    uint8_t *cards;   /* one byte per CARD bytes of payload, set when an old one is written (NULL until then) */
    int64_t size;     /* payload bytes */
} LargeInfo;

#define AGE_YOUNG 0
#define AGE_OLD 1
#define AGE_REMEMBERED 2
#define CARD 512

/*
 * What compiled code reads to allocate without calling the runtime: when `fast` is set, a new object of `total` bytes
 * (header included, 16-byte aligned) takes [cursor, cursor + total) of the nursery while that is within `limit`; the
 * nursery's memory is already zero. Anything else calls larva_gc_alloc / larva_gc_array. Reached through
 * __imp_larva_heap; the layout is fixed (compiled code knows these offsets).
 */
typedef struct {
    int32_t fast;
    int32_t unused;
    char *cursor;
    char *limit;
} LarvaHeap;

LARVA_API LarvaHeap larva_heap;
#if !defined(LARVA_SHARED_RUNTIME) || !defined(_WIN32)
LARVA_API LarvaHeap *__imp_larva_heap = &larva_heap;
#endif

/* ── Threads: their records and the runtime's locks ─────────────────── */

#ifdef _WIN32
#define THREAD_LOCAL __declspec(thread)
#else
#define THREAD_LOCAL _Thread_local
#endif

#define THREAD_RUNNING 0
#define THREAD_STOPPED 1   /* at a safepoint, or blocked in the runtime: its registers and stack pointer are saved */
#define THREAD_DONE 2

typedef struct LarvaThread {
    struct LarvaThread *next;
    int64_t id;
    volatile int32_t state;
    volatile int32_t finished;   /* its function returned (or threw) */
    uintptr_t stack_high;        /* the top of its stack */
    uintptr_t saved_sp;          /* where its stack's words start while it is stopped */
    uintptr_t registers[16];     /* its general registers when it stopped */
    LarvaHeap heap;              /* its nursery block, while several threads run */
    size_t block;
    void (*code)(void *);
    void *env;                   /* what `code` takes: a root while the thread is alive */
    void **pins;                 /* the objects its functions pinned (larva_pin), most recent last */
    size_t pin_count, pin_capacity;
#ifdef _WIN32
    HANDLE os;
#else
    pthread_t os;
#endif
    int32_t depth;               /* calls into Larva code from another language (larva_runtime_enter) not left yet */
    int32_t attached;            /* another language's thread (or the first one that entered): stopped while outside */
    int32_t outside;             /* calls out to another language's code (callbacks: larva_runtime_callout) not back yet */
    uint64_t stopped_out;        /* bit n: the call out at depth n stopped the thread (one inside a collection does not) */
} LarvaThread;

static THREAD_LOCAL LarvaThread *this_thread;
static LarvaThread main_record = { NULL, 1, THREAD_RUNNING, 0, 0, 0, {0}, {0, 0, NULL, NULL}, (size_t)-1, NULL, NULL, NULL, 0, 0 };
static LarvaThread *thread_list;          /* the threads that have not finished (the main one first) */
static volatile int threading;            /* a thread was started: the runtime's shared state is locked from then on */
static volatile int64_t threads_alive = 1;
static int64_t next_thread_id = 1;
static int shared_heap = 1;               /* one thread runs: it allocates through larva_heap (inline in compiled code) */
static volatile int stop_world;           /* a collection waits for every other thread to stop */
static LarvaThread *volatile world_stopper;  /* the thread that stopped the world (it runs while the others wait) */
static volatile long running_count;       /* threads running (not stopped, not done), the collector apart: changed
                                             atomically (threads of other languages enter and leave without a lock) */

#ifdef _WIN32
#define RUNNING_ADD(n) _InterlockedExchangeAdd(&running_count, (n))
#define FULL_FENCE() MemoryBarrier()
#else
#define RUNNING_ADD(n) __atomic_fetch_add(&running_count, (n), __ATOMIC_SEQ_CST)
#define FULL_FENCE() __atomic_thread_fence(__ATOMIC_SEQ_CST)
#endif

#ifdef _WIN32
static CRITICAL_SECTION rt_lock, world_lock;
static CONDITION_VARIABLE world_stopped, world_resumed;
static void lock_init(CRITICAL_SECTION *lock) { InitializeCriticalSectionAndSpinCount(lock, 4000); }
#define LOCK(l) EnterCriticalSection(&(l))
#define UNLOCK(l) LeaveCriticalSection(&(l))
#define WAIT(c, l) SleepConditionVariableCS(&(c), &(l), INFINITE)
#define WAKE_ALL(c) WakeAllConditionVariable(&(c))
#else
static pthread_mutex_t rt_lock, world_lock;
static pthread_cond_t world_stopped = PTHREAD_COND_INITIALIZER, world_resumed = PTHREAD_COND_INITIALIZER;
static void lock_init(pthread_mutex_t *lock) {
    pthread_mutexattr_t attributes;
    pthread_mutexattr_init(&attributes);
    pthread_mutexattr_settype(&attributes, PTHREAD_MUTEX_RECURSIVE);
    pthread_mutex_init(lock, &attributes);
    pthread_mutexattr_destroy(&attributes);
}
#define LOCK(l) pthread_mutex_lock(&(l))
#define UNLOCK(l) pthread_mutex_unlock(&(l))
#define WAIT(c, l) pthread_cond_wait(&(c), &(l))
#define WAKE_ALL(c) pthread_cond_broadcast(&(c))
#endif

/* The runtime's shared state (the allocator, its tables): locked once threads exist. Re-entrant. */
static int rt_enter(void) {
    if (!threading)
        return 0;
    LOCK(rt_lock);
    return 1;
}

static void rt_leave(int locked) {
    if (locked)
        UNLOCK(rt_lock);
}

/*
 * Saves the calling thread's registers and stack pointer in its record: what a collection scans while it is stopped. It
 * is a macro, so the capture happens in the frame that then waits: that frame and those above it stay as they are while
 * the thread is stopped, and a value a callee-saved register held is in the saved registers or in one of those frames.
 */
#ifdef _WIN32
#define SAVE_REGISTERS(thread) do { \
        CONTEXT context_; \
        RtlCaptureContext(&context_); \
        DWORD64 values_[16] = {context_.Rax, context_.Rbx, context_.Rcx, context_.Rdx, context_.Rsi, context_.Rdi, context_.Rbp, \
            context_.R8, context_.R9, context_.R10, context_.R11, context_.R12, context_.R13, context_.R14, context_.R15, context_.Rsp}; \
        for (int r_ = 0; r_ < 16; r_++) \
            (thread)->registers[r_] = (uintptr_t)values_[r_]; \
        (thread)->saved_sp = (uintptr_t)context_.Rsp; \
    } while (0)
#else
#define SAVE_REGISTERS(thread) do { \
        jmp_buf registers_; \
        setjmp(registers_); \
        memset((thread)->registers, 0, sizeof (thread)->registers); \
        memcpy((thread)->registers, &registers_, sizeof registers_ < sizeof (thread)->registers ? sizeof registers_ : sizeof (thread)->registers); \
        volatile uintptr_t here_ = (uintptr_t)&here_; \
        (thread)->saved_sp = here_ < (uintptr_t)&registers_ ? here_ : (uintptr_t)&registers_; \
    } while (0)
#endif

static LarvaThread *current_record(void) {
    LarvaThread *me = this_thread;
    return me ? me : &main_record;
}

/* The calling thread stops (for a collection, or while it waits in the runtime): its registers were saved. */
static void become_stopped(LarvaThread *me) {
    LOCK(world_lock);
    me->state = THREAD_STOPPED;
    RUNNING_ADD(-1);
    WAKE_ALL(world_stopped);
    UNLOCK(world_lock);
}

/* It runs again, once no collection is going on. */
static void become_running(LarvaThread *me) {
    LOCK(world_lock);
    while (stop_world)
        WAIT(world_resumed, world_lock);
    me->state = THREAD_RUNNING;
    RUNNING_ADD(1);
    UNLOCK(world_lock);
}

/* A wait in the runtime (sleeping, joining, a lock, a condition, input): a collection need not wait for this thread. In the
   function that waits (see SAVE_REGISTERS); BLOCKING_LEAVE() after the wait. */
#define BLOCKING_ENTER() do { \
        if (threading) { \
            LarvaThread *blocked_ = current_record(); \
            SAVE_REGISTERS(blocked_); \
            become_stopped(blocked_); \
        } \
    } while (0)

static void blocking_leave(void) {
    if (threading)
        become_running(current_record());
}

/* Stopped at a safepoint until the collection another thread runs is over (in the poll's own frame). */
#define STOP_HERE() do { \
        LarvaThread *stopped_ = current_record(); \
        SAVE_REGISTERS(stopped_); \
        become_stopped(stopped_); \
        become_running(stopped_); \
    } while (0)

/* ── Pointer table (open addressing) ─────────────────────────────── */

typedef struct {
    uintptr_t key;    /* 0 = empty, 1 = deleted */
    int64_t value;
    uint8_t kind;
    uint8_t mark;     /* a heap cell reached by the collector */
} Entry;

typedef struct {
    Entry *entries;
    size_t capacity, count, used;
} Table;

static size_t hash_pointer(uintptr_t key) {
    key ^= key >> 33;
    key *= 0xff51afd7ed558ccdULL;
    key ^= key >> 33;
    return (size_t)key;
}

static Entry *table_find(Table *t, uintptr_t key) {
    /* 0 marks an empty entry and 1 a removed one: neither is an address (a stack slot holding 1 would match a removed entry). */
    if (t->capacity == 0 || key <= 1)
        return NULL;
    size_t i = hash_pointer(key) & (t->capacity - 1);
    for (;;) {
        Entry *e = &t->entries[i];
        if (e->key == 0)
            return NULL;
        if (e->key == key)
            return e;
        i = (i + 1) & (t->capacity - 1);
    }
}

static void table_put(Table *t, uintptr_t key, int64_t value, uint8_t kind);

static void table_grow(Table *t) {
    Entry *old = t->entries;
    size_t old_capacity = t->capacity;
    /* Sized for what is live (removed entries are dropped by the rehash), at most a quarter full: churn (many objects made
       and freed) rehashes in place instead of growing the table forever. */
    size_t capacity = 1024;
    while (capacity < (t->count + 1) * 4)
        capacity *= 2;
    t->capacity = capacity;
    t->entries = (Entry *)calloc(t->capacity, sizeof(Entry));
    if (!t->entries) {
        fputs("larva: out of memory\n", stderr);
        larva_exit(101);
    }
    t->count = t->used = 0;
    for (size_t i = 0; i < old_capacity; i++)
        if (old[i].key > 1)
            table_put(t, old[i].key, old[i].value, old[i].kind);
    free(old);
}

static void table_put(Table *t, uintptr_t key, int64_t value, uint8_t kind) {
    if ((t->used + 1) * 2 > t->capacity)
        table_grow(t);
    size_t i = hash_pointer(key) & (t->capacity - 1);
    Entry *tombstone = NULL;
    for (;;) {
        Entry *e = &t->entries[i];
        if (e->key == key) {
            e->value = value;
            e->kind = kind;
            e->mark = 0;
            return;
        }
        if (e->key == 1 && !tombstone)
            tombstone = e;
        if (e->key == 0) {
            if (tombstone)
                e = tombstone;
            else
                t->used++;
            e->key = key;
            e->value = value;
            e->kind = kind;
            e->mark = 0;
            t->count++;
            return;
        }
        i = (i + 1) & (t->capacity - 1);
    }
}

static int table_remove(Table *t, uintptr_t key) {
    Entry *e = table_find(t, key);
    if (!e)
        return 0;
    e->key = 1;
    t->count--;
    return 1;
}

/* ── State ───────────────────────────────────────────────────────── */

static Table live;          /* payload / cell → size, kind (heap cells, large gc objects) */
static int large_index_stale = 1;  /* a large object was made or freed since index_large (a copy into one looks it up) */
static Table frames;        /* function address → index into root_sets */
static Table finalizers;    /* gc payload → its finalizer */
static Table region_of;     /* gc payload → the id of its open arena region (an instance, not the region's number) */

/*
 * An open arena region: compiled code names a region by its number in the function, so a callee's region 0 inside its
 * caller's region 0 is another instance (with its own id). Each keeps the objects made in it, so closing it costs its own
 * objects (an object freed before, by `delete`, has no entry in `region_of` with this id any more and is skipped).
 */
typedef struct Region {
    int32_t number;
    int64_t id;
    void **objects;
    size_t count, capacity;
} Region;
static Region *regions;
static size_t region_count, region_capacity;
static int64_t region_ids;
/* Regions taken off the stack whose objects are being finalized and freed: still roots meanwhile. */
static Region *closing_regions;
static size_t closing_count, closing_capacity;
static void push_pointer(void ***list, size_t *count, size_t *capacity, void *item);

typedef struct { uint16_t reg; int32_t offset; int32_t size; } Root;
typedef struct { Root *roots; size_t count; } RootSet;
static RootSet *root_sets;
static size_t root_set_count;
static int stack_maps_loaded;

static int64_t allocations, frees, errors, collections, collected, since_collection, finalized, collected_cells;
static int finalizing;  /* finalizers running: collections wait */
static int64_t threshold = 4096;
/*
 * Diagnostics (LARVA_GC_STRESS, _VERIFY, _QUARANTINE, _NOSMALL, _GENERATIONS, _THRESHOLD, _NURSERY, LARVA_STATS) are in
 * the runtime only when it is built with LARVA_DIAGNOSTICS (LARVA_DIAGNOSTICS=1 when a program is built). Otherwise these
 * settings are constants and their code is gone: smaller programs, and nothing to test on the way.
 */
#ifdef LARVA_DIAGNOSTICS
static int fixed_threshold;  /* LARVA_GC_THRESHOLD: no growing with the heap */
static int stress;
static int quarantine;  /* collected objects are poisoned and kept out of the allocator */
#else
enum { fixed_threshold = 0, stress = 0, quarantine = 0 };
#endif
static int collect_requested;  /* GC.Collect(): the next safepoint collects */
static int64_t gc_live;        /* gc objects alive outside the nursery */
static int64_t bytes_since;    /* bytes allocated outside the nursery since the last collection */
static int64_t live_bytes;     /* bytes alive after the last collection */
#ifdef LARVA_DIAGNOSTICS
static int stats_enabled;      /* LARVA_STATS: count what the nursery made (it is not counted otherwise) */
#else
enum { stats_enabled = 0 };
#endif

static int64_t old_bytes, old_objects;           /* old since the last major collection (its survivors and promotions) */
static int64_t major_bytes = (int64_t)64 << 20, major_objects = 1 << 20;
static int major_due;
static int64_t minors, majors;
static int64_t minor_ns, major_ns;   /* time spent collecting (LARVA_STATS) */
static int64_t barrier_calls, poll_calls;
static int64_t promoted_total, pinned_total;
static volatile int64_t sync_handles;   /* mutex and condition handles alive (LARVA_STATS: a leak shows as growth) */
#ifdef LARVA_DIAGNOSTICS
#ifdef _WIN32
#define SYNC_MADE() InterlockedIncrement64(&sync_handles)
#define SYNC_FREED() InterlockedDecrement64(&sync_handles)
#else
#define SYNC_MADE() __atomic_add_fetch(&sync_handles, 1, __ATOMIC_RELAXED)
#define SYNC_FREED() __atomic_sub_fetch(&sync_handles, 1, __ATOMIC_RELAXED)
#endif
#else
#define SYNC_MADE() ((void)0)
#define SYNC_FREED() ((void)0)
#endif

static int64_t now_ns(void) {
#ifdef _WIN32
    static LARGE_INTEGER frequency;
    LARGE_INTEGER counter;
    if (!frequency.QuadPart)
        QueryPerformanceFrequency(&frequency);
    QueryPerformanceCounter(&counter);
    return (int64_t)((double)counter.QuadPart * 1e9 / (double)frequency.QuadPart);
#else
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
#endif
}
static void **remembered;
static size_t remembered_count, remembered_capacity;
static void **carded;
static size_t carded_count, carded_capacity;

/* The program's own collector (`gc: custom`, installed by System.GC.Install): where objects' memory comes from and
   goes back to, and when to collect. Its functions are Antril code: while one runs, objects it allocates take memory
   from the runtime and no collection starts. Memory freed during a collection goes back once the collection is done. */
static void *(*custom_allocate)(uint64_t);
static void (*custom_release)(void *);
static int32_t (*custom_poll)(int64_t, int64_t);
static int in_custom;
static int collecting;
static int64_t custom_asked = -1;  /* since_collection when the collector last said no */
static void **custom_pending;
static size_t custom_pending_count, custom_pending_capacity;

/* Safepoints in compiled code read this flag and call larva_poll only when it is set: a collection may be due (enough
   allocated, GC.Collect, stress, or a custom collector to ask). Code reaches it through __imp_larva_poll_pending, the
   pointer an import from larva_rt.dll uses; a static runtime (and a POSIX shared one) defines that pointer itself. */
LARVA_API volatile int32_t larva_poll_pending;
#if !defined(LARVA_SHARED_RUNTIME) || !defined(_WIN32)
LARVA_API volatile int32_t *__imp_larva_poll_pending = &larva_poll_pending;
#endif

static int generational(void);
static int nursery_due(void);

static int allocation_due(void) {
    if (fixed_threshold)
        return since_collection >= threshold;
    if (!generational())
        return since_collection >= threshold || bytes_since >= ((int64_t)32 << 20) && bytes_since >= live_bytes * 2;
    return nursery_due() || bytes_since >= ((int64_t)32 << 20) || major_due;
}

static void update_poll_pending(void) {
    larva_poll_pending = stop_world || stress || collect_requested || custom_poll != NULL || allocation_due();
}

static void *fail_alloc(void) {
    fputs("larva: out of memory\n", stderr);
    larva_exit(101);
    return NULL;
}

/* ── Heap cells ──────────────────────────────────────────────────── */

static void *alloc_unlocked(int64_t size, int64_t align);

LARVA_API void *larva_alloc(int64_t size, int64_t align) {
    int locked = rt_enter();
    void *block = alloc_unlocked(size, align);
    rt_leave(locked);
    return block;
}

static void *alloc_unlocked(int64_t size, int64_t align) {
    size_t bytes = size > 0 ? (size_t)size : 1;
    size_t alignment = align > 8 ? (size_t)align : 8;
    void *block = larva_aligned_alloc(bytes, alignment);
    if (!block)
        return fail_alloc();
    memset(block, 0, bytes);
    table_put(&live, (uintptr_t)block, (int64_t)bytes, KIND_HEAP);
    allocations++;
    bytes_since += (int64_t)bytes;
    return block;
}

/*
 * Raw memory (`alloc v`, a `*mut T` freed by the program): vtables, interface tables, objects when no collector manages
 * them. A root (what it holds stays alive) that no collection frees, however it is reached: the program may keep the
 * pointer anywhere (a plain global, a field the collector does not follow). It does not count toward the next collection.
 */
LARVA_API void *larva_raw_alloc(int64_t size, int64_t align) {
    size_t bytes = size > 0 ? (size_t)size : 1;
    size_t alignment = align > 8 ? (size_t)align : 8;
    void *block = larva_aligned_alloc(bytes, alignment);
    if (!block)
        return fail_alloc();
    memset(block, 0, bytes);
    int locked = rt_enter();
    table_put(&live, (uintptr_t)block, (int64_t)bytes, KIND_PAYLOAD);
    allocations++;
    rt_leave(locked);
    return block;
}

/* The cell a thrown value travels in: a root until the handler that catches it frees it (nothing else holds it then). */
LARVA_API void *larva_exception_cell(int64_t size, int64_t align) {
    int locked = rt_enter();
    void *cell = alloc_unlocked(size, align);
    Entry *e = table_find(&live, (uintptr_t)cell);
    if (e)
        e->kind = KIND_PAYLOAD;
    rt_leave(locked);
    return cell;
}

static void free_unlocked(void *pointer);

LARVA_API void larva_free(void *pointer) {
    int locked = rt_enter();
    free_unlocked(pointer);
    rt_leave(locked);
}

static void free_unlocked(void *pointer) {
    if (!pointer)
        return;
    Entry *e = table_find(&live, (uintptr_t)pointer);
    if (!e || (e->kind != KIND_HEAP && e->kind != KIND_PAYLOAD)) {
        errors++;
        return;
    }
    table_remove(&live, (uintptr_t)pointer);
    larva_aligned_free(pointer);
    frees++;
}

/* ── Types the runtime makes (code that gives none) ───────────────── */

/* A conservative type of `size` payload bytes, or an array one of header `size` and `stride` (leaf: holds no handles). */
static const LarvaType *untyped(uint32_t size, uint32_t stride, int array, int leaf, int domain) {
    static Table made;  /* key: (size, stride, array, leaf, domain) packed; value: the type */
    uintptr_t key = ((uintptr_t)size << 34) ^ ((uintptr_t)stride << 3) ^ (uintptr_t)(array ? 2 : 0) ^ (uintptr_t)(array == 2 ? 1u << 30 : 0) ^ (uintptr_t)(leaf ? 4 : 0)
        ^ ((uintptr_t)(domain & 0xFF) << 23) ^ 1u << 31;
    Entry *e = table_find(&made, key);
    if (e)
        return (const LarvaType *)(intptr_t)e->value;
    LarvaType *type = (LarvaType *)calloc(1, sizeof(LarvaType));
    if (!type)
        return (const LarvaType *)fail_alloc();
    type->size = size;
    type->stride = stride;
    /* array 2: an object ending with an array in place (TYPE_TRAILING). */
    type->flags = (array == 2 ? TYPE_TRAILING : array ? TYPE_ARRAY : 0) | (leaf ? TYPE_LEAF : TYPE_CONSERVATIVE) | ((uint32_t)(domain & 0xFF) << 8);
    table_put(&made, key, (int64_t)(intptr_t)type, 0);
    return type;
}

/* The payload bytes of an object (an array's from its length). */
static int64_t payload_bytes(const GcHeader *header) {
    /* A forwarded object's first word is its copy (an array's length is gone): its size is kept in the count. */
    if (header->flags & FLAG_FORWARDED)
        return header->refcount;
    const LarvaType *type = header->type;
    if (type->flags & (TYPE_ARRAY | TYPE_TRAILING)) {
        int64_t length = *(const int64_t *)((const char *)header + GC_HEADER + ((type->flags & TYPE_TRAILING) ? type->size - 8 : 0));
        return (int64_t)type->size + (length > 0 ? length : 0) * (int64_t)type->stride;
    }
    return type->size;
}

/* Header and payload, 16-byte aligned, at least one word of payload (where a forwarded object keeps its copy). */
static int64_t total_bytes(int64_t payload) {
    if (payload < 8)
        payload = 8;
    return GC_HEADER + ((payload + 15) & ~(int64_t)15);
}

/* ── Small objects (the old generation) ────────────────────────── */

/* Old gc objects of up to SMALL_MAX bytes (header included) live in chunks of CHUNK bytes, aligned to CHUNK, each chunk
   for one size class. A slot comes from its class's free list, else from the bump pointer of the class's newest chunk;
   the header says whether a slot holds an object (`custom` is SLOT_FREE when it does not). The collector finds a chunk
   from an address by masking it, and the slot from the offset. Larger objects, and memory from the program's own
   collector, take the general path (the `live` table). */
#define CHUNK ((size_t)1 << 18)
#define CHUNK_DATA 64
#define ARENA_CHUNKS 64
#define SMALL_MAX 2048
#define SLOT_FREE ((int8_t)-1)
#define CLASS_COUNT 23

typedef struct Chunk {
    uint32_t block;       /* slot size in bytes, header included */
    uint32_t count;       /* slots in the chunk */
    uint32_t bump;        /* slots handed out so far (the others were never used) */
    uint32_t size_class;
    char *free;           /* its free slots, linked through their first word */
    struct Chunk *next_partial;
    uint32_t listed;      /* in its class's list of chunks with free slots */
} Chunk;

static const uint32_t class_blocks[CLASS_COUNT] = {
    32, 48, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 640, 768, 896, 1024, 1280, 1536, 1792, 2048};
static uint8_t class_of_units[SMALL_MAX / 16 + 1];  /* (header + size) in 16-byte units, rounded up → size class */
static int classes_ready;
static Chunk *current_chunk[CLASS_COUNT];
/* Free slots are kept by chunk: a class lists its chunks that have some, and whoever needs slots takes one chunk's list
   whole (the collector's threads too, without walking it under their lock). */
static Chunk *partial_chunks[CLASS_COUNT];
static char *fill_list[CLASS_COUNT];   /* the free slots the program's own old allocations take from */
static uint8_t *chunk_map;                          /* one byte per chunk from small_low: 1 a chunk */
static size_t chunk_map_size;
static Chunk **chunks;
static size_t chunk_count, chunk_capacity;
static char *arena_next, *arena_end;
static uintptr_t small_low = UINTPTR_MAX, small_high;  /* the addresses chunks lie in: other words are not small objects */
/* Whether any object ever had an arena region or a finalizer: collections skip looking for them until one does. */
static int regions_used, finalizers_used;
#ifdef LARVA_DIAGNOSTICS
static int small_disabled;  /* LARVA_GC_NOSMALL=1: every object takes the general path (diagnosis) */
#else
enum { small_disabled = 0 };
#endif

static void init_classes(void) {
    size_t c = 0;
    for (size_t units = 0; units <= SMALL_MAX / 16; units++) {
        while (class_blocks[c] < units * 16)
            c++;
        class_of_units[units] = (uint8_t)c;
    }
    classes_ready = 1;
}

static char *chunk_slot(Chunk *chunk, size_t index) { return (char *)chunk + CHUNK_DATA + index * chunk->block; }

static Chunk *new_chunk(uint32_t size_class) {
    if (arena_next == arena_end) {
        char *arena = (char *)larva_aligned_alloc(CHUNK * ARENA_CHUNKS, CHUNK);
        if (!arena)
            return (Chunk *)fail_alloc();
        arena_next = arena;
        arena_end = arena + CHUNK * ARENA_CHUNKS;
        uintptr_t old_low = small_low;
        if ((uintptr_t)arena < small_low)
            small_low = (uintptr_t)arena;
        if ((uintptr_t)arena_end > small_high)
            small_high = (uintptr_t)arena_end;
        size_t size = (small_high - small_low) / CHUNK;
        uint8_t *map = (uint8_t *)calloc(size, 1);
        if (!map)
            return (Chunk *)fail_alloc();
        for (size_t c = 0; c < chunk_count; c++)
            map[((uintptr_t)chunks[c] - small_low) / CHUNK] = chunk_map[((uintptr_t)chunks[c] - old_low) / CHUNK];
        free(chunk_map);
        chunk_map = map;
        chunk_map_size = size;
    }
    Chunk *chunk = (Chunk *)arena_next;
    arena_next += CHUNK;
    chunk->block = class_blocks[size_class];
    chunk->count = (uint32_t)((CHUNK - CHUNK_DATA) / chunk->block);
    chunk->bump = 0;
    chunk->size_class = size_class;
    chunk->free = NULL;
    chunk->next_partial = NULL;
    chunk->listed = 0;
    chunk_map[((uintptr_t)chunk - small_low) / CHUNK] = 1;
    if (chunk_count == chunk_capacity) {
        chunk_capacity = chunk_capacity ? chunk_capacity * 2 : 64;
        chunks = (Chunk **)realloc(chunks, chunk_capacity * sizeof(Chunk *));
        if (!chunks)
            return (Chunk *)fail_alloc();
    }
    chunks[chunk_count++] = chunk;
    return chunk;
}

/* The header of the small object whose payload is at `word`, or NULL when it is not one. */
static GcHeader *small_object(const void *word) {
    uintptr_t address = (uintptr_t)word;
    if (address < small_low || address >= small_high)
        return NULL;
    uintptr_t base = address & ~(uintptr_t)(CHUNK - 1);
    if (!chunk_map[(base - small_low) / CHUNK])
        return NULL;
    Chunk *chunk = (Chunk *)base;
    uintptr_t offset = address - base;
    if (offset < CHUNK_DATA + GC_HEADER)
        return NULL;
    offset -= CHUNK_DATA + GC_HEADER;
    if (offset % chunk->block != 0 || offset / chunk->block >= chunk->bump)
        return NULL;
    GcHeader *header = (GcHeader *)(address - GC_HEADER);
    return header->domain == SLOT_FREE ? NULL : header;
}

/* The free slots of one chunk of the class, taken whole (NULL: no chunk has any). */
static char *take_free_list(uint32_t size_class) {
    Chunk *chunk = partial_chunks[size_class];
    if (!chunk)
        return NULL;
    partial_chunks[size_class] = chunk->next_partial;
    chunk->listed = 0;
    char *list = chunk->free;
    chunk->free = NULL;
    return list;
}

/* An old slot of `total` bytes (header included), zeroed. */
static char *small_allocate(int64_t total) {
    if (!classes_ready)
        init_classes();
    uint32_t size_class = class_of_units[(total + 15) / 16];
    char *slot = fill_list[size_class];
    if (!slot)
        slot = take_free_list(size_class);
    if (slot) {
        fill_list[size_class] = *(char **)slot;
    } else {
        Chunk *chunk = current_chunk[size_class];
        if (!chunk || chunk->bump == chunk->count)
            chunk = current_chunk[size_class] = new_chunk(size_class);
        slot = chunk_slot(chunk, chunk->bump++);
    }
    memset(slot, 0, (size_t)class_blocks[size_class]);
    return slot;
}

/* Gives a small object's slot back to its class (kept out of use under quarantine). */
static void small_free(GcHeader *header) {
    Chunk *chunk = (Chunk *)((uintptr_t)header & ~(uintptr_t)(CHUNK - 1));
    header->domain = SLOT_FREE;
    if (quarantine)
        return;
    *(char **)header = chunk->free;
    chunk->free = (char *)header;
    if (!chunk->listed) {
        chunk->listed = 1;
        chunk->next_partial = partial_chunks[chunk->size_class];
        partial_chunks[chunk->size_class] = chunk;
    }
}

/* ── The nursery ─────────────────────────────────────────────────── */

/*
 * Young objects are made in the nursery: blocks of NURSERY_BLOCK bytes in one reserved range of address space, whose memory
 * is zero before use. Compiled code takes [cursor, cursor + total) of the current block; when it runs out, the runtime
 * gives it the next free block. A minor collection copies the reachable young objects out (to the old generation), except
 * those a word of the stack, a register, a heap cell or a conservative object points at: those are pinned, and their
 * whole block stays (RETAINED) as part of the old generation until a major collection finds nothing alive in it. The
 * other blocks are zeroed and free again. Objects larger than NURSERY_OBJECT_MAX, objects with a finalizer or in an arena
 * region, and objects without a type (CONSERVATIVE) are made old directly.
 */
#define NURSERY_BLOCK ((size_t)64 << 10)
#define NURSERY_RESERVE ((size_t)1 << 30)
#define NURSERY_OBJECT_MAX 2048

enum { BLOCK_UNUSED, BLOCK_FREE, BLOCK_ACTIVE, BLOCK_RETAINED };

typedef struct {
    uint8_t state;
    uint8_t pinned;       /* holds a pinned object (this collection) */
    uint32_t used;        /* bytes of objects from the block's start */
    uint32_t *starts;     /* object offsets, made when an ambiguous word points in (this collection) */
    uint32_t start_count, start_capacity;
    uint32_t starts_used; /* how far the walk went: a block still filling extends them from there */
    uint32_t dirty;       /* bytes to zero before it is used again (zeroed then, while they go into the cache) */
} NurseryBlock;

static char *nursery_low, *nursery_high;
static NurseryBlock *nursery_blocks;
static size_t nursery_block_count, nursery_used_blocks;   /* blocks in the range; blocks ever handed out */
static size_t *free_blocks;
static size_t free_block_count;
static size_t *active_blocks;      /* the blocks handed out since the last minor collection */
static size_t active_count;
static size_t current_block = (size_t)-1;
/* Blocks between minor collections, adapted to what survives: from 8 MB, doubled while most of it survives (up to 64 MB),
   halved only after a long run of collections where almost nothing did. A nursery that shrinks at the first quiet
   collection promotes what would have died soon after (a tree being built), and the old generation pays for it. */
#define NURSERY_MIN 128
#define NURSERY_MAX 1024
#define NURSERY_QUIET_RUN 16
static size_t nursery_target = NURSERY_MIN;
static int nursery_quiet;  /* minor collections in a row where almost nothing survived */
static int nursery_disabled;        /* LARVA_GC_NOSMALL, quarantine, or the reservation failed */
static int64_t retained_blocks;

static void nursery_init(void) {
    if (nursery_low || nursery_disabled)
        return;
#ifdef _WIN32
    nursery_low = (char *)VirtualAlloc(NULL, NURSERY_RESERVE, MEM_RESERVE, PAGE_NOACCESS);
#else
    void *range = mmap(NULL, NURSERY_RESERVE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    nursery_low = range == MAP_FAILED ? NULL : (char *)range;
#endif
    if (!nursery_low) {
        nursery_disabled = 1;
        return;
    }
    nursery_high = nursery_low + NURSERY_RESERVE;
    nursery_block_count = NURSERY_RESERVE / NURSERY_BLOCK;
    nursery_blocks = (NurseryBlock *)calloc(nursery_block_count, sizeof(NurseryBlock));
    free_blocks = (size_t *)malloc(nursery_block_count * sizeof(size_t));
    active_blocks = (size_t *)malloc(nursery_block_count * sizeof(size_t));
    if (!nursery_blocks || !free_blocks || !active_blocks)
        fail_alloc();
}

static int in_nursery(const void *word) { return (const char *)word >= nursery_low && (const char *)word < nursery_high; }

static char *block_start(size_t block) { return nursery_low + block * NURSERY_BLOCK; }

/* Closes the block a heap was filling (how much of it holds objects). */
static void close_block(LarvaHeap *heap, size_t *current) {
    if (*current != (size_t)-1 && heap->cursor)
        nursery_blocks[*current].used = (uint32_t)(heap->cursor - block_start(*current));
    *current = (size_t)-1;
    heap->cursor = heap->limit = NULL;
}

/* Closes the block compiled code was filling, and every thread's. */
static void close_current_block(void) {
    close_block(&larva_heap, &current_block);
    for (LarvaThread *thread = thread_list; thread; thread = thread->next)
        close_block(&thread->heap, &thread->block);
}

/* A zeroed block for young objects (0 when the reservation is used up), for a heap. */
static int open_block_for(LarvaHeap *heap, size_t *current) {
    size_t block;
    if (free_block_count > 0) {
        block = free_blocks[--free_block_count];
    } else if (nursery_used_blocks < nursery_block_count) {
        block = nursery_used_blocks++;
#ifdef _WIN32
        if (!VirtualAlloc(block_start(block), NURSERY_BLOCK, MEM_COMMIT, PAGE_READWRITE))
            return 0;
#endif
    } else {
        /* The reserve is used up: retained blocks hold it (a major collection frees those whose pinned objects died), and
           objects are made old meanwhile. Without this the old generation would have to fill on its own first. */
        major_due = 1;
        larva_poll_pending = 1;
        return 0;
    }
    if (nursery_blocks[block].dirty) {
        memset(block_start(block), 0, nursery_blocks[block].dirty);
        nursery_blocks[block].dirty = 0;
    }
    nursery_blocks[block].state = BLOCK_ACTIVE;
    nursery_blocks[block].used = 0;
    nursery_blocks[block].pinned = 0;
    active_blocks[active_count++] = block;
    *current = block;
    heap->cursor = block_start(block);
    heap->limit = block_start(block) + NURSERY_BLOCK;
    return 1;
}

/* How many threads' targets a collection waits for, at most. Threads that make little do not need a target each (a server's,
   most of them waiting: it would only be memory); when collections follow one another closely, more do, as each one stops
   them all. */
#define NURSERY_SHARE_MIN 4
#define NURSERY_SHARE_MAX 16
#define NURSERY_OFTEN ((int64_t)20000000)   /* ns between two collections */
#define NURSERY_SELDOM ((int64_t)80000000)
static size_t nursery_share = NURSERY_SHARE_MIN;
static int64_t last_minor_ns;

/* Due once the blocks handed out reach the target: with threads, a target per running thread (each fills its own blocks). */
static int nursery_due(void) {
    size_t threads = (size_t)threads_alive < nursery_share ? (size_t)threads_alive : nursery_share;
    return active_count >= nursery_target * (threads > 0 ? threads : 1);
}

/* ── gc objects ──────────────────────────────────────────────────── */

static GcHeader *header_of(void *payload) { return (GcHeader *)((char *)payload - GC_HEADER); }

static LargeInfo *large_info(GcHeader *header) { return (LargeInfo *)((char *)header - sizeof(LargeInfo)); }

/* An old object: a chunk slot, or a large block (its info first), or memory from the program's collector. */
static void *old_allocate(const LarvaType *type, int64_t payload) {
    int64_t total = total_bytes(payload);
    int custom = custom_allocate && !in_custom;
    int small = !custom && total <= SMALL_MAX && !small_disabled;
    char *block;
    GcHeader *header;
    if (small) {
        block = small_allocate(total);
        header = (GcHeader *)block;
    } else if (custom) {
        in_custom++;
        block = (char *)custom_allocate((uint64_t)total);
        in_custom--;
        if (!block)
            return fail_alloc();
        memset(block, 0, (size_t)total);
        header = (GcHeader *)block;
        header->flags |= FLAG_CUSTOM;
    } else {
        block = (char *)larva_aligned_alloc((size_t)total + sizeof(LargeInfo), 16);
        if (!block)
            return fail_alloc();
        memset(block, 0, (size_t)total + sizeof(LargeInfo));
        header = (GcHeader *)(block + sizeof(LargeInfo));
        header->flags = FLAG_LARGE;
        ((LargeInfo *)block)->size = payload;
        bytes_since += total;
    }
    if (!small)
        large_index_stale = 1;
    header->type = type;
    header->refcount = 1;
    header->domain = (int8_t)(type->flags >> 8);
    header->age = AGE_OLD;
    void *object = (char *)header + GC_HEADER;
    if (!small)
        table_put(&live, (uintptr_t)object, payload, KIND_GC);
    gc_live++;
    allocations++;
    since_collection++;
    /* An object made old by the program grows the old generation like a promotion does (a collection's own promotions are
       counted by the collection): without this, a program whose objects skip the nursery (too large, conservative, or the
       nursery's reserve used up) would never make a major collection due. */
    if (!collecting) {
        old_bytes += total;
        old_objects++;
        if (old_bytes > major_bytes || old_objects > major_objects)
            major_due = 1;
    }
    return object;
}

static int nursery_ok;   /* young objects may be made (update_fast's conditions, threads apart) */

/* A new object of `type` (`payload` bytes): young in the nursery when it can be, else old. */
static void *gc_allocate(const LarvaType *type, int64_t payload) {
    if (payload < 0)
        payload = 0;
    int64_t total = total_bytes(payload);
    void *object;
    if (nursery_ok && !(type->flags & TYPE_CONSERVATIVE) && total <= NURSERY_OBJECT_MAX) {
        /* One thread: larva_heap (the block compiled code fills too); several: the thread's own block. */
        LarvaThread *me = shared_heap ? NULL : this_thread;
        LarvaHeap *heap = me ? &me->heap : &larva_heap;
        int fits = heap->cursor && heap->cursor + total <= heap->limit;
        if (!fits) {
            int locked = rt_enter();
            size_t *current = me ? &me->block : &current_block;
            close_block(heap, current);
            fits = open_block_for(heap, current);
            rt_leave(locked);
        }
        if (fits) {
            GcHeader *header = (GcHeader *)heap->cursor;
            heap->cursor += total;
            header->type = type;
            header->refcount = 1;
            header->domain = (int8_t)(type->flags >> 8);
            object = (char *)header + GC_HEADER;
            if (nursery_due())
                larva_poll_pending = 1;
            return object;
        }
    }
    int locked = rt_enter();
    object = old_allocate(type, payload);
    if (region_count > 0) {
        GcHeader *header = header_of(object);
        header->flags |= FLAG_REGION;
        Region *region = &regions[region_count - 1];
        table_put(&region_of, (uintptr_t)object, region->id, 0);
        push_pointer(&region->objects, &region->count, &region->capacity, object);
        regions_used = 1;
    }
    rt_leave(locked);
    if (allocation_due())
        larva_poll_pending = 1;
    return object;
}

static void release_custom(void *block) {
    if (!custom_release)
        return;  /* the collector was removed: its memory stays where it is */
    in_custom++;
    custom_release(block);
    in_custom--;
}

/* Frees an old object (a chunk slot or a large block; never one in the nursery). */
static void gc_free(void *payload) {
    gc_live--;
    GcHeader *header = header_of(payload);
    if (header->flags & FLAG_FINALIZER)
        table_remove(&finalizers, (uintptr_t)payload);
    if (header->flags & FLAG_REGION)
        table_remove(&region_of, (uintptr_t)payload);
    if (small_object(payload)) {
        small_free(header);
        frees++;
        return;
    }
    table_remove(&live, (uintptr_t)payload);
    large_index_stale = 1;
    if (header->flags & FLAG_LARGE) {
        free(large_info(header)->cards);
        larva_aligned_free(large_info(header));
    } else if (!collecting) {
        release_custom(header);
    } else {
        if (custom_pending_count == custom_pending_capacity) {
            custom_pending_capacity = custom_pending_capacity ? custom_pending_capacity * 2 : 64;
            custom_pending = (void **)realloc(custom_pending, custom_pending_capacity * sizeof(void *));
            if (!custom_pending)
                fail_alloc();
        }
        custom_pending[custom_pending_count++] = header;
    }
    frees++;
}

/* The object a nursery address is in (ACTIVE or RETAINED block), or NULL. */
static void *nursery_object(uintptr_t address);

static int is_gc(void *payload) {
    if (in_nursery(payload))
        return nursery_object((uintptr_t)payload) == payload;
    if (small_object(payload))
        return 1;
    Entry *e = table_find(&live, (uintptr_t)payload);
    return e && e->kind == KIND_GC;
}

/* An object of a type compiled code describes (the slow path of the inline allocation, and every allocation it does not inline). */
LARVA_API void *larva_gc_alloc(const LarvaType *type, int64_t size) { return gc_allocate(type, size); }

/* An array of `length` elements of a type compiled code describes (`type` is the element's map, `size` the array header). */
LARVA_API void *larva_gc_array(const LarvaType *type, int64_t length) {
    char *array = (char *)gc_allocate(type, (int64_t)type->size + (length > 0 ? length : 0) * (int64_t)type->stride);
    *(int64_t *)(array + ((type->flags & TYPE_TRAILING) ? type->size - 8 : 0)) = length;
    return array;
}

/* An object compiled code gives no type for: its words are scanned conservatively and it is never moved. */
LARVA_API void *larva_gc_new(int64_t size, int64_t align) {
    (void)align;
    return gc_allocate(untyped((uint32_t)(size > 0 ? size : 0), 0, 0, 0, 0), size);
}

/* The same, for code of GC domain `domain` (the object's header says so). */
LARVA_API void *larva_gc_new_in(int64_t size, int64_t align, int64_t domain) {
    (void)align;
    return gc_allocate(untyped((uint32_t)(size > 0 ? size : 0), 0, 0, 0, (int)domain), size);
}

/* The GC domain of a gc object (its header's byte). */
LARVA_API int64_t larva_gc_domain(void *handle) {
    return handle ? (int64_t)(header_of(handle)->domain & 0x3F) : 0;
}

/* What retain and release check: a nursery address is taken as the handle it is (finding its object walks the block),
   an old one is looked up. */
static int counted_handle(void *payload) {
    return in_nursery(payload) || is_gc(payload);
}

/* A reference count moved by `n`: the new value. Plain while one thread runs, atomic once threads exist (compiled code
   counts inline the same way: an atomic add in a program that starts threads). */
#ifdef _WIN32
static int32_t rc_add(int32_t *count, int32_t n) {
    return threading ? _InterlockedExchangeAdd((volatile long *)count, n) + n : (*count += n);
}
#else
static int32_t rc_add(int32_t *count, int32_t n) {
    return threading ? __atomic_add_fetch(count, n, __ATOMIC_ACQ_REL) : (*count += n);
}
#endif

LARVA_API void larva_gc_retain(void *handle) {
    if (!handle)
        return;
    if (!counted_handle(handle)) {
        errors++;
        return;
    }
    if (header_of(handle)->domain & DOMAIN_UNCOUNTED)
        return;
    rc_add(&header_of(handle)->refcount, 1);
}

static void push_pointer(void ***list, size_t *count, size_t *capacity, void *item) {
    if (*count == *capacity) {
        *capacity = *capacity ? *capacity * 2 : 256;
        *list = (void **)realloc(*list, *capacity * sizeof(void *));
        if (!*list)
            fail_alloc();
    }
    (*list)[(*count)++] = item;
}

static void remember(void *payload) { push_pointer(&remembered, &remembered_count, &remembered_capacity, payload); }

/* Young objects with a finalizer: a minor collection keeps the dead ones (and runs their finalizers). */
static void **young_finalizable;
static size_t young_finalizable_count, young_finalizable_capacity;

/* Runs an object's finalizer, once (its entry is removed first). */
static void finalize(void *payload) {
    Entry *e = table_find(&finalizers, (uintptr_t)payload);
    if (!e)
        return;
    void (*finalizer)(void *) = (void (*)(void *))(intptr_t)e->value;
    table_remove(&finalizers, (uintptr_t)payload);
    header_of(payload)->flags &= (uint8_t)~FLAG_FINALIZER;
    finalized++;
    finalizing++;
    finalizer(payload);
    finalizing--;
}

LARVA_API void larva_gc_finalizer(void *handle, void *finalizer) {
    if (!handle)
        return;
    /* The table and the young list are shared state: under the runtime's lock once threads exist. */
    int locked = rt_enter();
    if (is_gc(handle)) {
        GcHeader *header = header_of(handle);
        table_put(&finalizers, (uintptr_t)handle, (int64_t)(intptr_t)finalizer, 0);
        header->flags |= FLAG_FINALIZER;
        finalizers_used = 1;
        if (header->age == AGE_YOUNG)
            push_pointer(&young_finalizable, &young_finalizable_count, &young_finalizable_capacity, handle);
    }
    rt_leave(locked);
}

static void each_slot(void *payload, void (*visit)(void **slot), void (*ambiguous)(const uint8_t *, int64_t), void (*cell)(uintptr_t));

/* Objects whose count reached 0, still to free: a death releases what the object holds, which may die too (a list, so a
   long chain is not a deep recursion). */
/* Some code of the program counts references (entry info bit 18): a thread's environment was retained for it. */
static int counted_program;

static void **rc_dying;
static size_t rc_dying_count, rc_dying_capacity;
static int rc_draining;

static void rc_drop_slot(void **slot) {
    void *child = *slot;
    if (!child)
        return;
    GcHeader *header = header_of(child);
    if (header->domain & DOMAIN_UNCOUNTED)  /* also a free slot (SLOT_FREE) */
        return;
    if (rc_add(&header->refcount, -1) == 0)
        push_pointer(&rc_dying, &rc_dying_count, &rc_dying_capacity, child);
}

/* An object's count reached 0: it dies, and the handles it holds lose an owner. The dying list, the draining flag and the
   allocator it frees into are shared: under the runtime's lock once threads exist (the count itself was moved atomically). */
LARVA_API void larva_rc_dead(void *handle) {
    int locked = rt_enter();
    push_pointer(&rc_dying, &rc_dying_count, &rc_dying_capacity, handle);
    if (rc_draining) {
        rt_leave(locked);
        return;
    }
    rc_draining = 1;
    while (rc_dying_count > 0) {
        void *object = rc_dying[--rc_dying_count];
        GcHeader *header = header_of(object);
        if (in_nursery(object))
            continue;  /* young (a program that also traces): the next minor collection takes it */
        if (header->flags & FLAG_FINALIZER) {
            /* The finalizer borrows the object (native code passes handles at +0): one reference for the call, given up
               after it; the object dies then unless the finalizer kept it. */
            header->refcount = 1;
            finalize(object);
            if (rc_add(&header->refcount, -1) == 0)
                push_pointer(&rc_dying, &rc_dying_count, &rc_dying_capacity, object);
            continue;
        }
        each_slot(object, rc_drop_slot, NULL, NULL);
        gc_free(object);
    }
    rc_draining = 0;
    rt_leave(locked);
}

LARVA_API void larva_gc_release(void *handle) {
    if (!handle)
        return;
    if (!counted_handle(handle)) {
        errors++;
        return;
    }
    GcHeader *header = header_of(handle);
    if (header->domain & DOMAIN_UNCOUNTED)
        return;
    if (rc_add(&header->refcount, -1) == 0)
        larva_rc_dead(handle);
}

/* The cell of a global that holds handles: allocated on first use, as a heap cell (so the collector scans it). */
LARVA_API void *larva_global(void **slot, int64_t size) {
    if (!*slot) {
        int locked = rt_enter();
        if (!*slot) {
            void *cell = alloc_unlocked(size, 16);
            Entry *e = table_find(&live, (uintptr_t)cell);
            if (e)
                e->kind = KIND_ROOT;
            *slot = cell;
        }
        rt_leave(locked);
    }
    return *slot;
}

/* A zeroed array with its length in the first 8 bytes; elements start at `header` (code that gives no element type). */
/* `managed`: 1 a gc array, 2 its elements hold no references, 4 an object ending with the array in place (`header` reaches
   the elements, the length is the word before them); bits 8..15 the domain. */
LARVA_API void *larva_array_new(int64_t length, int64_t header, int64_t stride, int32_t managed) {
    char *array;
    if (managed & 1)
        array = (char *)gc_allocate(untyped((uint32_t)header, (uint32_t)stride, (managed & 4) ? 2 : 1, (managed & 3) == 3, (managed >> 8) & 0xFF),
            header + (length > 0 ? length : 0) * stride);
    else
        array = (char *)larva_alloc(header + (length > 0 ? length : 0) * stride, header < 16 ? header : 16);
    *(int64_t *)(array + ((managed & 4) ? header - 8 : 0)) = length;
    return array;
}

/*
 * The write barrier, after `size` bytes were stored at `slot` inside the gc object `owner`: compiled code calls it only when
 * the owner is old (its age byte is AGE_OLD). An object is remembered whole (scanned at the next minor collection); a large
 * one marks the cards written, so a big array is not scanned whole for one store.
 */
static void gc_wb_unlocked(void *owner, void *slot, int64_t size);

#ifdef _WIN32
static int age_old_to_remembered(GcHeader *header) {
    return _InterlockedCompareExchange8((volatile char *)&header->age, AGE_REMEMBERED, AGE_OLD) == AGE_OLD;
}
#else
static int age_old_to_remembered(GcHeader *header) {
    uint8_t expected = AGE_OLD;
    return __atomic_compare_exchange_n(&header->age, &expected, AGE_REMEMBERED, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
}
#endif

/* With threads the barrier takes the runtime's lock only the first time an object becomes remembered (or carded): the
   age moves 1 → 2 by an atomic compare-exchange, and a card's byte is set by whoever writes it. */
LARVA_API void larva_gc_wb(void *owner, void *slot, int64_t size) {
    if (!threading) {
        gc_wb_unlocked(owner, slot, size);
        return;
    }
    barrier_calls++;
    if (!owner)
        return;
    GcHeader *header = header_of(owner);
    if (header->domain == SLOT_FREE)
        return;
    if (!(header->flags & FLAG_LARGE)) {
        if (header->age == AGE_OLD && age_old_to_remembered(header)) {
            int locked = rt_enter();
            remember(owner);
            rt_leave(locked);
        }
        return;
    }
    if (header->age != AGE_OLD)
        return;
    LargeInfo *info = large_info(header);
    size_t count = ((size_t)info->size + CARD - 1) / CARD;
    if (!info->cards) {
        int locked = rt_enter();
        if (!info->cards) {
            uint8_t *cards = (uint8_t *)calloc(count ? count : 1, 1);
            if (!cards)
                fail_alloc();
            info->cards = cards;
        }
        rt_leave(locked);
    }
    int64_t from = (char *)slot - (char *)owner, to = from + (size > 0 ? size : 8) - 1;
    for (int64_t card = from / CARD; card <= to / CARD; card++)
        if (card >= 0 && (size_t)card < count)
            info->cards[card] = 1;
    if (!(header->flags & FLAG_CARDED)) {
        int locked = rt_enter();
        if (!(header->flags & FLAG_CARDED)) {
            header->flags |= FLAG_CARDED;
            push_pointer(&carded, &carded_count, &carded_capacity, owner);
        }
        rt_leave(locked);
    }
}

static void gc_wb_unlocked(void *owner, void *slot, int64_t size) {
    barrier_calls++;
    if (!owner)
        return;
    GcHeader *header = header_of(owner);
    if (header->age != AGE_OLD || header->domain == SLOT_FREE)
        return;
    if (!(header->flags & FLAG_LARGE)) {
        header->age = AGE_REMEMBERED;
        remember(owner);
        return;
    }
    LargeInfo *info = large_info(header);
    size_t count = ((size_t)info->size + CARD - 1) / CARD;
    if (!info->cards) {
        info->cards = (uint8_t *)calloc(count ? count : 1, 1);
        if (!info->cards)
            fail_alloc();
    }
    int64_t from = (char *)slot - (char *)owner, to = from + (size > 0 ? size : 8) - 1;
    for (int64_t card = from / CARD; card <= to / CARD; card++)
        if (card >= 0 && (size_t)card < count)
            info->cards[card] = 1;
    if (!(header->flags & FLAG_CARDED)) {
        header->flags |= FLAG_CARDED;
        push_pointer(&carded, &carded_count, &carded_capacity, owner);
    }
}

/*
 * Pins: a function that borrows inside a gc object pins it until it returns. They are taken and given back by the same
 * thread, most recent first, so each thread keeps them on a stack of its own (no lock); collections read every thread's.
 */
LARVA_API void larva_pin(void *handle) {
    LarvaThread *me = this_thread ? this_thread : &main_record;
    if (me->pin_count == me->pin_capacity) {
        size_t capacity = me->pin_capacity ? me->pin_capacity * 2 : 16;
        void **grown = (void **)realloc(me->pins, capacity * sizeof(void *));
        if (!grown)
            fail_alloc();
        me->pins = grown;
        me->pin_capacity = capacity;
    }
    me->pins[me->pin_count++] = handle;
}

LARVA_API void larva_unpin(void *handle) {
    if (!handle)
        return;
    LarvaThread *me = this_thread ? this_thread : &main_record;
    for (size_t i = me->pin_count; i > 0; i--) {
        if (me->pins[i - 1] == handle) {
            memmove(&me->pins[i - 1], &me->pins[i], (me->pin_count - i) * sizeof(void *));
            me->pin_count--;
            return;
        }
    }
}

/* Every thread's pins (the main thread's record holds its own even before threads exist). */
static void scan_pins(void (*visit)(uintptr_t)) {
    for (size_t i = 0; i < main_record.pin_count; i++)
        visit((uintptr_t)main_record.pins[i]);
    for (LarvaThread *thread = thread_list; thread; thread = thread->next) {
        if (thread == &main_record)
            continue;
        for (size_t i = 0; i < thread->pin_count; i++)
            visit((uintptr_t)thread->pins[i]);
    }
}

/*
 * Handles: objects another language holds (Larva.Polyglot). A handle is a slot's index + 1 (its low 32 bits) and the
 * slot's generation (its high 32; 0 is null). A slot is a precise root: a minor collection moves its object and updates
 * it, a major one marks it, and a handle used after it was freed is caught by its generation. Slots live in chunks that
 * never move, so larva_handle_get reads one without a lock; making and freeing take the runtime's lock, which a
 * collection holds. A handle owns a reference (in reference counting, the object lives while the handle does).
 */
#define HANDLE_CHUNK_BITS 12
#define HANDLE_CHUNK ((uint32_t)1 << HANDLE_CHUNK_BITS)
#define HANDLE_CHUNKS 4096   /* 16M handles at once */

typedef struct {
    void *object;            /* NULL: free */
    uint32_t generation;     /* moves on each free */
    uint32_t next_free;      /* the next free slot's index + 1 (0: none) */
} HandleSlot;

static HandleSlot *handle_chunks[HANDLE_CHUNKS];
static uint32_t handle_made;        /* slots made so far */
static uint32_t handle_free_list;   /* the first free slot's index + 1 (0: none) */
static int64_t handle_live;

static void handle_misuse(uint64_t handle) {
    fflush(stdout);
    fprintf(stderr, "larva: handle %llx is not one the runtime gave, or was freed\n", (unsigned long long)handle);
    larva_exit(101);
}

static HandleSlot *handle_slot(uint64_t handle) {
    uint32_t low = (uint32_t)handle;
    if (low == 0 || (low - 1) >> HANDLE_CHUNK_BITS >= HANDLE_CHUNKS)
        return NULL;
    HandleSlot *chunk = handle_chunks[(low - 1) >> HANDLE_CHUNK_BITS];
    if (!chunk)
        return NULL;
    HandleSlot *slot = &chunk[(low - 1) & (HANDLE_CHUNK - 1)];
    return slot->object && slot->generation == (uint32_t)(handle >> 32) ? slot : NULL;
}

/* A handle to a gc object (0 for null): a root until larva_handle_free. */
LARVA_API uint64_t larva_handle_new(void *object) {
    if (!object)
        return 0;
    int locked = rt_enter();
    uint32_t index;
    HandleSlot *slot;
    if (handle_free_list) {
        index = handle_free_list - 1;
        slot = &handle_chunks[index >> HANDLE_CHUNK_BITS][index & (HANDLE_CHUNK - 1)];
        handle_free_list = slot->next_free;
    } else {
        if (handle_made == HANDLE_CHUNKS * HANDLE_CHUNK) {
            fputs("larva: more than 16M handles at once\n", stderr);
            larva_exit(101);
        }
        index = handle_made;
        HandleSlot **chunk = &handle_chunks[index >> HANDLE_CHUNK_BITS];
        if (!*chunk && !(*chunk = (HandleSlot *)calloc(HANDLE_CHUNK, sizeof(HandleSlot))))
            fail_alloc();
        handle_made++;
        slot = &(*chunk)[index & (HANDLE_CHUNK - 1)];
    }
    slot->object = object;
    slot->next_free = 0;
    handle_live++;
    if (counted_handle(object))
        larva_gc_retain(object);
    uint64_t handle = (uint64_t)slot->generation << 32 | (uint64_t)(index + 1);
    rt_leave(locked);
    return handle;
}

/* The object of a handle (NULL for 0). A handle that was freed, or was never made, stops the program. */
LARVA_API void *larva_handle_get(uint64_t handle) {
    if ((uint32_t)handle == 0)
        return NULL;
    HandleSlot *slot = handle_slot(handle);
    if (!slot)
        handle_misuse(handle);
    return slot->object;
}

/* Gives a handle back: its object is no longer a root (in reference counting, it loses the handle's reference). */
LARVA_API void larva_handle_free(uint64_t handle) {
    if ((uint32_t)handle == 0)
        return;
    int locked = rt_enter();
    HandleSlot *slot = handle_slot(handle);
    if (!slot) {
        rt_leave(locked);
        handle_misuse(handle);
        return;
    }
    void *object = slot->object;
    slot->object = NULL;
    slot->generation++;
    slot->next_free = handle_free_list;
    handle_free_list = (uint32_t)handle;
    handle_live--;
    if (counted_handle(object))
        larva_gc_release(object);
    rt_leave(locked);
}

/* How many handles are held. */
LARVA_API int64_t larva_handle_count(void) { return handle_live; }

/* Every held handle's slot (the collections' roots). */
static void each_handle(void (*visit)(void **slot)) {
    for (uint32_t i = 0; i < handle_made; i++) {
        HandleSlot *slot = &handle_chunks[i >> HANDLE_CHUNK_BITS][i & (HANDLE_CHUNK - 1)];
        if (slot->object)
            visit(&slot->object);
    }
}

/* ── Arena regions ───────────────────────────────────────────────── */

/* Whether an object a region recorded is still that region's (not freed since, its address not reused elsewhere). */
static int region_member(void *object, int64_t id) {
    Entry *e = table_find(&region_of, (uintptr_t)object);
    return e && e->value == id;
}

/* Whether compiled code may allocate inline (in the nursery): not inside arena regions, with the program's own collector,
   a fixed threshold, quarantine, or without generations. */
static void update_fast(void) {
    if (!classes_ready)
        init_classes();
    nursery_init();
    int fast = !nursery_disabled && !quarantine && !small_disabled && !fixed_threshold && region_count == 0 && !custom_allocate
        && !custom_poll && generational();
    if (!fast)
        close_current_block();
    nursery_ok = fast;
    larva_heap.fast = fast && shared_heap;
}

LARVA_API void larva_region_enter(int32_t region) {
    if (region_count == region_capacity) {
        size_t capacity = region_capacity ? region_capacity * 2 : 16;
        Region *grown = (Region *)realloc(regions, capacity * sizeof(Region));
        if (!grown)
            fail_alloc();
        memset(grown + region_capacity, 0, (capacity - region_capacity) * sizeof(Region));
        regions = grown;
        region_capacity = capacity;
    }
    Region *opened = &regions[region_count++];  /* keeps the object list a region at this depth had (emptied) */
    opened->number = region;
    opened->id = ++region_ids;
    opened->count = 0;
    update_fast();
}

/* Closes the innermost open region: finalizers first (everything in it is still there for them), then frees. It is off
   the stack first (a finalizer that allocates allocates in the enclosing region) and its objects stay roots meanwhile. */
static void close_innermost_region(void) {
    if (closing_count == closing_capacity) {
        closing_capacity = closing_capacity ? closing_capacity * 2 : 8;
        closing_regions = (Region *)realloc(closing_regions, closing_capacity * sizeof(Region));
        if (!closing_regions)
            fail_alloc();
    }
    size_t at = closing_count++;
    size_t depth = --region_count;
    closing_regions[at] = regions[depth];
    regions[depth].objects = NULL;
    regions[depth].count = regions[depth].capacity = 0;
    update_fast();
    /* By index: a finalizer may open and close regions of its own (both arrays may move). The last made is finalized
       first, as a block's locals go: what was made later may use what was made before it. */
    for (size_t i = closing_regions[at].count; i-- > 0;)
        if (i < closing_regions[at].count && region_member(closing_regions[at].objects[i], closing_regions[at].id))
            finalize(closing_regions[at].objects[i]);
    for (size_t i = 0; i < closing_regions[at].count; i++)
        if (region_member(closing_regions[at].objects[i], closing_regions[at].id))
            gc_free(closing_regions[at].objects[i]);  /* removes the entry: an address recorded twice is freed once */
    Region closed = closing_regions[at];
    closing_count = at;
    if (depth < region_capacity && !regions[depth].objects) {
        regions[depth].objects = closed.objects;  /* the next region at this depth reuses the list */
        regions[depth].capacity = closed.capacity;
    } else {
        free(closed.objects);
    }
    if (region_count == 0 && region_of.count == 0 && region_of.capacity > 1024) {
        free(region_of.entries);  /* after a big region the table shrinks back instead of staying its largest size */
        memset(&region_of, 0, sizeof region_of);
    }
}

LARVA_API void larva_region_exit(int32_t region) {
    /* The innermost open region with this number (the generated code closes its own regions innermost first). */
    size_t at = region_count;
    while (at > 0 && regions[at - 1].number != region)
        at--;
    if (at == 0) {
        errors++;
        return;
    }
    if (at != region_count)
        errors++;  /* regions above it were left open: they close with it */
    while (region_count >= at)
        close_innermost_region();
}

LARVA_API int32_t larva_region_depth(void) { return (int32_t)region_count; }

/* An exception leaves a frame: the regions it opened (above `depth`) close. */
LARVA_API void larva_region_unwind(int32_t depth) {
    while ((int32_t)region_count > depth)
        close_innermost_region();
    update_fast();
}

#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
/* ── Stack maps ──────────────────────────────────────────────────── */

static const uint8_t *align8(const uint8_t *p) { return (const uint8_t *)(((uintptr_t)p + 7) & ~(uintptr_t)7); }

/* Parses consecutive version-3 tables (one per object file) from the image's stack map section. */
static void parse_stack_maps(const uint8_t *p, const uint8_t *end) {
    while (p + 16 <= end) {
        if (*p != 3) {          /* padding between the tables of different objects */
            p++;
            continue;
        }
        uint32_t functions = *(const uint32_t *)(p + 4);
        uint32_t constant_count = *(const uint32_t *)(p + 8);
        const uint8_t *function_table = p + 16;
        const uint64_t *constants = (const uint64_t *)(function_table + 24 * (size_t)functions);
        const uint8_t *record = (const uint8_t *)(constants + constant_count);
        for (uint32_t f = 0; f < functions; f++) {
            uint64_t address = *(const uint64_t *)(function_table + 24 * (size_t)f);
            uint64_t records = *(const uint64_t *)(function_table + 24 * (size_t)f + 16);
            size_t capacity = 0, count = 0;
            Root *roots = NULL;
            for (uint64_t r = 0; r < records; r++) {
                uint16_t locations = *(const uint16_t *)(record + 14);
                const uint8_t *location = record + 16;
                for (uint16_t l = 0; l + 1 < locations; l += 2, location += 24) {
                    uint8_t kind = location[0], size_kind = location[12];
                    int32_t size_value = *(const int32_t *)(location + 20);
                    int64_t size = size_kind == 5 ? (int64_t)constants[size_value] : size_value;
                    if (kind != 2)
                        continue;
                    if (count == capacity) {
                        capacity = capacity ? capacity * 2 : 4;
                        roots = (Root *)realloc(roots, capacity * sizeof(Root));
                        if (!roots)
                            fail_alloc();
                    }
                    roots[count].reg = *(const uint16_t *)(location + 4);
                    roots[count].offset = *(const int32_t *)(location + 8);
                    roots[count].size = (int32_t)size;
                    count++;
                }
                record = align8(record + 16 + 12 * (size_t)locations);
                uint16_t live_outs = *(const uint16_t *)(record + 2);
                record = align8(record + 4 + 4 * (size_t)live_outs);
            }
            root_sets = (RootSet *)realloc(root_sets, (root_set_count + 1) * sizeof(RootSet));
            if (!root_sets)
                fail_alloc();
            root_sets[root_set_count].roots = roots;
            root_sets[root_set_count].count = count;
            table_put(&frames, (uintptr_t)address, (int64_t)root_set_count, 0);
            root_set_count++;
        }
        p = record;
    }
}

#ifdef _WIN32
/* Reads the stack map section of one image (linkers truncate section names to 8 characters: ".llvm_st"). */
static void load_image_stack_maps(uint8_t *base) {
    IMAGE_DOS_HEADER *dos = (IMAGE_DOS_HEADER *)base;
    IMAGE_NT_HEADERS64 *nt = (IMAGE_NT_HEADERS64 *)(base + dos->e_lfanew);
    IMAGE_SECTION_HEADER *section = IMAGE_FIRST_SECTION(nt);
    for (WORD s = 0; s < nt->FileHeader.NumberOfSections; s++, section++) {
        if (memcmp(section->Name, ".llvm_st", 8) == 0) {
            const uint8_t *start = base + section->VirtualAddress;
            parse_stack_maps(start, start + section->Misc.VirtualSize);
        }
    }
}

/* The program and every Larva DLL it loaded: each image is read once (images loaded later are read when they appear). */
static HMODULE seen_images[256];
static DWORD seen_image_count;

static void load_stack_maps(void) {
    stack_maps_loaded = 1;
    HMODULE images[256];
    DWORD bytes = 0;
    if (!K32EnumProcessModules(GetCurrentProcess(), images, sizeof images, &bytes)) {
        if (seen_image_count == 0) {
            seen_images[seen_image_count++] = GetModuleHandleW(NULL);
            load_image_stack_maps((uint8_t *)seen_images[0]);
        }
        return;
    }
    for (DWORD i = 0; i < bytes / sizeof(HMODULE) && i < 256; i++) {
        DWORD k = 0;
        while (k < seen_image_count && seen_images[k] != images[i])
            k++;
        if (k < seen_image_count || seen_image_count == 256)
            continue;
        seen_images[seen_image_count++] = images[i];
        load_image_stack_maps((uint8_t *)images[i]);
    }
}

#else
static void load_stack_maps(void) { stack_maps_loaded = 1; }
#endif

#pragma optimize("", on)
/* ── Finding objects from ambiguous words ────────────────────────── */

/* Large gc objects sorted by address (rebuilt when one was made or freed): what a pointer into one belongs to. */
static uintptr_t *large_starts, *large_ends;
static size_t large_count, large_capacity;
static size_t large_indexed_live = (size_t)-1;

static int compare_addresses(const void *a, const void *b) {
    uintptr_t x = *(const uintptr_t *)a, y = *(const uintptr_t *)b;
    return x < y ? -1 : x > y;
}

static void index_large(void) {
    large_index_stale = 0;
    large_count = 0;
    for (size_t i = 0; i < live.capacity; i++) {
        Entry *e = &live.entries[i];
        if (e->key <= 1 || e->kind != KIND_GC)
            continue;
        if (large_count == large_capacity) {
            large_capacity = large_capacity ? large_capacity * 2 : 64;
            large_starts = (uintptr_t *)realloc(large_starts, large_capacity * sizeof(uintptr_t));
            large_ends = (uintptr_t *)realloc(large_ends, large_capacity * sizeof(uintptr_t));
            if (!large_starts || !large_ends)
                fail_alloc();
        }
        large_starts[large_count++] = e->key;
    }
    qsort(large_starts, large_count, sizeof(uintptr_t), compare_addresses);
    for (size_t i = 0; i < large_count; i++)
        /* The bytes it was allocated with, not its length's: another thread's new array may not have its length yet. */
        large_ends[i] = large_starts[i] + (uintptr_t)table_find(&live, large_starts[i])->value;
}

/* The object starts of a nursery block, by walking it: once per collection, and a block still filling (objects are only
   ever added at its end) is walked on from where the last walk stopped, so registering each new object (a finalizer)
   costs its own object, not the whole block again. */
static void block_starts(NurseryBlock *block, size_t index) {
    uint32_t count = block->start_count, capacity = block->start_capacity;
    uint32_t *starts = block->starts;
    if (!starts) {
        count = 0;
        capacity = 64;
        starts = (uint32_t *)malloc(capacity * sizeof(uint32_t));
        if (!starts)
            fail_alloc();
        block->starts_used = 0;
    }
    char *base = block_start(index);
    uint32_t at = block->starts_used;
    while (at < block->used) {
        GcHeader *header = (GcHeader *)(base + at);
        if (!header->type)
            break;  /* not written yet (another thread's object): the next walk starts here */
        if (count == capacity) {
            capacity *= 2;
            starts = (uint32_t *)realloc(starts, capacity * sizeof(uint32_t));
            if (!starts)
                fail_alloc();
        }
        starts[count++] = at;
        at += (uint32_t)total_bytes(payload_bytes(header));
    }
    block->starts = starts;
    block->start_count = count;
    block->start_capacity = capacity;
    block->starts_used = at;
}

static size_t *walked_blocks;
static size_t walked_count, walked_capacity;

/*
 * A block's `used` is written when it closes: while it is being filled, the cursor of whoever fills it says how far the
 * objects go. One thread: larva_heap (compiled code allocates inline in it). With threads each thread fills its own block
 * (this thread's first, the others' through the thread list: a thread that joined the list or left it did so under the
 * runtime's lock, which the callers that ask about another thread's block hold).
 */
static void refresh_block_used(size_t index) {
    NurseryBlock *block = &nursery_blocks[index];
    if (index == current_block) {
        if (larva_heap.cursor)
            block->used = (uint32_t)(larva_heap.cursor - block_start(index));
        return;
    }
    if (shared_heap)
        return;
    LarvaThread *me = this_thread;
    if (me && me->block == index) {
        if (me->heap.cursor)
            block->used = (uint32_t)(me->heap.cursor - block_start(index));
        return;
    }
    for (LarvaThread *thread = thread_list; thread; thread = thread->next) {
        if (thread->block != index)
            continue;
        /* Another thread's cursor only moves forward while it fills the block: a stale reading never lowers `used`. */
        char *cursor = thread->heap.cursor;
        if (cursor && (uint32_t)(cursor - block_start(index)) > block->used)
            block->used = (uint32_t)(cursor - block_start(index));
        return;
    }
}

static void *nursery_object(uintptr_t address) {
    if (!in_nursery((void *)address))
        return NULL;
    size_t index = (size_t)((char *)address - nursery_low) / NURSERY_BLOCK;
    NurseryBlock *block = &nursery_blocks[index];
    if (block->state != BLOCK_ACTIVE && block->state != BLOCK_RETAINED)
        return NULL;
    uint32_t offset = (uint32_t)(address - (uintptr_t)block_start(index));
    refresh_block_used(index);
    if (offset >= block->used)
        return NULL;
    if (!block->starts) {
        block_starts(block, index);
        if (walked_count == walked_capacity) {
            walked_capacity = walked_capacity ? walked_capacity * 2 : 64;
            walked_blocks = (size_t *)realloc(walked_blocks, walked_capacity * sizeof(size_t));
        }
        walked_blocks[walked_count++] = index;
    } else if (block->starts_used < block->used) {
        block_starts(block, index);  /* the objects made since the last walk */
    }
    /* The last start at or before the offset. */
    uint32_t low = 0, high = block->start_count;
    if (high == 0)
        return NULL;
    while (high - low > 1) {
        uint32_t middle = (low + high) / 2;
        if (block->starts[middle] <= offset)
            low = middle;
        else
            high = middle;
    }
    uint32_t start = block->starts[low];
    if (start > offset)
        return NULL;
    GcHeader *header = (GcHeader *)(block_start(index) + start);
    if (offset >= start + total_bytes(payload_bytes(header)))
        return NULL;
    /* In a retained block only the pinned survivors are objects (the rest was copied out, or is dead). */
    if (block->state == BLOCK_RETAINED && (header->age == AGE_YOUNG || header->flags & FLAG_FORWARDED))
        return NULL;
    return (char *)header + GC_HEADER;
}

static void forget_walks(void) {
    for (size_t i = 0; i < walked_count; i++) {
        free(nursery_blocks[walked_blocks[i]].starts);
        nursery_blocks[walked_blocks[i]].starts = NULL;
    }
    walked_count = 0;
}

/* ── Major collection: marking ──────────────────────────────────── */

static void **mark_stack;
static size_t mark_count, mark_capacity;
static void **cell_stack;
static size_t cell_count, cell_capacity;

static void mark_object(GcHeader *header) {
    if (header->mark)
        return;
    header->mark = 1;
    push_pointer(&mark_stack, &mark_count, &mark_capacity, (char *)header + GC_HEADER);
}

/* A word that may be an object's or a heap cell's address (or point inside one): what it reaches stays. */
static void consider_ambiguous(uintptr_t address) {
    if (address < 4096)
        return;
    if (in_nursery((void *)address)) {
        void *object = nursery_object(address);
        if (object)
            mark_object(header_of(object));
        return;
    }
    if (address >= small_low && address < small_high) {
        uintptr_t base = address & ~(uintptr_t)(CHUNK - 1);
        if (chunk_map[(base - small_low) / CHUNK]) {
            Chunk *chunk = (Chunk *)base;
            uintptr_t offset = address - base;
            if (offset < CHUNK_DATA)
                return;
            size_t slot = (offset - CHUNK_DATA) / chunk->block;
            if (slot >= chunk->bump)
                return;
            GcHeader *header = (GcHeader *)chunk_slot(chunk, slot);
            if (header->domain != SLOT_FREE)
                mark_object(header);
            return;
        }
    }
    if (large_count > 0 && address >= large_starts[0] - GC_HEADER) {
        size_t low = 0, high = large_count;
        while (high - low > 1) {
            size_t middle = (low + high) / 2;
            if (large_starts[middle] - GC_HEADER <= address)
                low = middle;
            else
                high = middle;
        }
        if (address <= large_ends[low]) {
            mark_object(header_of((void *)large_starts[low]));
            return;
        }
    }
    /* Heap cells, by their address (and custom memory, which is in the live table too). */
    Entry *e = table_find(&live, address);
    if (!e)
        return;
    if (e->kind == KIND_HEAP) {
        if (!e->mark) {
            e->mark = 1;
            push_pointer(&cell_stack, &cell_count, &cell_capacity, (void *)address);
        }
    } else if (e->kind == KIND_GC) {
        mark_object(header_of((void *)address));
    }
}

static void scan_ambiguous(const uint8_t *start, int64_t size) {
    for (int64_t offset = 0; offset + 8 <= size; offset += 8)
        consider_ambiguous(*(const uintptr_t *)(start + offset));
}

/* Calls `visit` on each handle slot of an object, by its type (conservative objects: `ambiguous` on every word). */
static void each_slot(void *payload, void (*visit)(void **slot), void (*ambiguous)(const uint8_t *, int64_t), void (*cell)(uintptr_t)) {
    GcHeader *header = header_of(payload);
    const LarvaType *type = header->type;
    if (type->flags & TYPE_LEAF)
        return;
    if (type->flags & TYPE_CONSERVATIVE) {
        if (ambiguous)
            ambiguous((const uint8_t *)payload, payload_bytes(header));
        return;
    }
    char *base = (char *)payload;
    if (type->flags & TYPE_ARRAY) {
        int64_t length = *(int64_t *)payload;
        char *element = base + type->size;
        for (int64_t i = 0; i < length; i++, element += type->stride) {
            for (uint32_t k = 0; k < type->handles; k++)
                visit((void **)(element + type->offsets[k]));
            if (cell)
                for (uint32_t k = 0; k < type->cells; k++)
                    cell(*(uintptr_t *)(element + type->offsets[type->handles + k]));
        }
        return;
    }
    for (uint32_t k = 0; k < type->handles; k++)
        visit((void **)(base + type->offsets[k]));
    if (cell)
        for (uint32_t k = 0; k < type->cells; k++)
            cell(*(uintptr_t *)(base + type->offsets[type->handles + k]));
}

static void mark_slot(void **slot) {
    void *target = *slot;
    if (target)
        mark_object(header_of(target));
}

/* Scans what the mark stacks hold (objects and heap cells), and what they lead to. */
static void drain_marks(void) {
    while (mark_count > 0 || cell_count > 0) {
        while (mark_count > 0)
            each_slot(mark_stack[--mark_count], mark_slot, scan_ambiguous, consider_ambiguous);
        while (cell_count > 0) {
            void *cell = cell_stack[--cell_count];
            Entry *e = table_find(&live, (uintptr_t)cell);
            if (e)
                scan_ambiguous((const uint8_t *)cell, e->value);
        }
    }
}

#ifdef _WIN32
/*
 * The thread's registers and its stack, every word, from here to the top: compiled code keeps handles in registers and
 * stack slots as it likes; what they point into is pinned (a minor collection) or marked (a major one).
 */
static __declspec(noinline) void scan_stack(void (*visit)(uintptr_t)) {
    CONTEXT context;
    ULONG_PTR low, high;
    GetCurrentThreadStackLimits(&low, &high);
    RtlCaptureContext(&context);
    DWORD64 registers[] = {context.Rax, context.Rbx, context.Rcx, context.Rdx, context.Rsi, context.Rdi, context.Rbp,
        context.R8, context.R9, context.R10, context.R11, context.R12, context.R13, context.R14, context.R15};
    for (size_t r = 0; r < sizeof registers / sizeof registers[0]; r++)
        visit((uintptr_t)registers[r]);
    uintptr_t from = (uintptr_t)context.Rsp & ~(uintptr_t)7;
    if (from < low)
        from = low;
    for (uintptr_t at = from; at + 8 <= high; at += 8)
        visit(*(const uintptr_t *)at);
}

#else
/* The top (highest address) of the main thread's stack: where the conservative scan ends. */
/* The top (highest address) of the calling thread's stack. */
static uintptr_t this_stack_high(void) {
#ifdef __APPLE__
    return (uintptr_t)pthread_get_stackaddr_np(pthread_self());
#else
    pthread_attr_t attributes;
    void *address;
    size_t size;
    pthread_getattr_np(pthread_self(), &attributes);
    pthread_attr_getstack(&attributes, &address, &size);
    pthread_attr_destroy(&attributes);
    return (uintptr_t)address + size;
#endif
}

static uintptr_t stack_top(void) {
    if (this_thread && this_thread->stack_high)
        return this_thread->stack_high;
    static uintptr_t top;
    if (!top)
        top = this_stack_high();
    return top;
}

/* Every word between here and the top of the stack, after the callee-saved registers are spilled into this frame. */
static __attribute__((noinline)) void scan_stack(void (*visit)(uintptr_t)) {
    __builtin_unwind_init();
    volatile uintptr_t here = (uintptr_t)&here;
    uintptr_t low = here & ~(uintptr_t)7;
    for (uintptr_t at = low; at + 8 <= stack_top(); at += 8)
        visit(*(const uintptr_t *)at);
}
#endif

/* The stacks of the threads stopped for a collection (their saved registers, and their stack from where it stopped), and
   what each thread runs: the collecting thread's own stack is scan_stack's. */
static void scan_threads(void (*visit)(uintptr_t)) {
    for (LarvaThread *thread = thread_list; thread; thread = thread->next) {
        visit((uintptr_t)thread->env);
        /* A thread that has not run yet has no stack to scan (saved_sp is 0 until it first stops). */
        if (thread == this_thread || thread->state != THREAD_STOPPED || thread->saved_sp == 0)
            continue;
        for (size_t r = 0; r < 16; r++)
            visit(thread->registers[r]);
        for (uintptr_t at = thread->saved_sp & ~(uintptr_t)7; at + 8 <= thread->stack_high; at += 8)
            visit(*(const uintptr_t *)at);
    }
}

static void scan_stacks(void (*visit)(uintptr_t)) {
    scan_stack(visit);
    if (threading)
        scan_threads(visit);
}

/* ── Minor collection: copying the nursery out ──────────────────── */

static int64_t minor_cards_ns, minor_roots_ns, minor_copy_ns, minor_blocks_ns, cards_scanned, slots_evacuated, remembered_scanned;
static void **copy_queue;
static size_t copy_count, copy_capacity;
static int64_t promoted, promoted_bytes;

/* An ambiguous word during a minor collection: a young object it points into is pinned (it cannot move). */
static void pin_ambiguous(uintptr_t address) {
    if (!in_nursery((void *)address))
        return;
    size_t index = (size_t)((char *)address - nursery_low) / NURSERY_BLOCK;
    if (nursery_blocks[index].state != BLOCK_ACTIVE)
        return;
    void *object = nursery_object(address);
    if (!object)
        return;
    GcHeader *header = header_of(object);
    if (header->flags & FLAG_PINNED)
        return;
    header->flags |= FLAG_PINNED;
    nursery_blocks[index].pinned = 1;
    pinned_total++;
    push_pointer(&copy_queue, &copy_count, &copy_capacity, object);
}

static void pin_words(const uint8_t *start, int64_t size) {
    for (int64_t offset = 0; offset + 8 <= size; offset += 8)
        pin_ambiguous(*(const uintptr_t *)(start + offset));
}

/*
 * Copying in parallel. A minor collection copies with several threads: the collector and helpers parked between
 * collections (half the processors, up to GC_WORKERS_DEFAULT). Each has a stack of copies (and old objects) to scan and a
 * cache of old slots per size class; a stack that grows gives half to a shared list the idle ones take from. Two threads
 * may reach the same young object: each copies it, and a compare-exchange on the header's type word decides whose copy it
 * becomes (the word then holds the copy, tagged with bit 0, and the count the payload size); the other gives its slot
 * back. The payload stays as it was, so a thread that read the type before the exchange still reads the right length.
 */
#define GC_WORKERS_MAX 8
#define GC_WORKERS_DEFAULT 4    /* more stop paying: the copy waits on memory, and they share it */
#define LOCAL_SLOTS 32
#define SHARE_AT 2       /* a stack this deep gives half away while some thread is idle */
#define TAKE_AT_MOST 16

/* Each on cache lines of its own: the threads update theirs at every object. */
#ifdef _WIN32
#define GC_LINE_ALIGNED __declspec(align(128))
#else
#define GC_LINE_ALIGNED __attribute__((aligned(128)))
#endif
typedef struct GC_LINE_ALIGNED {
    void **stack;
    size_t count, capacity;
    char *slots[CLASS_COUNT];      /* old slots taken for promotions (free: SLOT_FREE), linked through their first word */
    int64_t promoted, promoted_bytes, live, evacuated;
} GcWorker;

static GcWorker gc_workers[GC_WORKERS_MAX];
static THREAD_LOCAL GcWorker *gc_worker;
static int gc_worker_count;        /* threads that copy, the collector included (0 until the first minor collection) */
#ifdef _WIN32
static CRITICAL_SECTION gc_share_lock, gc_alloc_lock, gc_pool_lock;
static CONDITION_VARIABLE gc_pool_start, gc_pool_done;
static long cas_add(volatile long *at, long n) { return _InterlockedExchangeAdd(at, n) + n; }
static int64_t cas_word(volatile int64_t *at, int64_t expected, int64_t value) { return _InterlockedCompareExchange64(at, value, expected); }
#define GC_PAUSE() _mm_pause()
#else
static pthread_mutex_t gc_share_lock, gc_alloc_lock, gc_pool_lock;
static pthread_cond_t gc_pool_start = PTHREAD_COND_INITIALIZER, gc_pool_done = PTHREAD_COND_INITIALIZER;
static long cas_add(volatile long *at, long n) { return __atomic_add_fetch(at, n, __ATOMIC_SEQ_CST); }
static int64_t cas_word(volatile int64_t *at, int64_t expected, int64_t value) {
    __atomic_compare_exchange_n(at, &expected, value, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return expected;
}
/* A spinning thread's pause: x86's pause, ARM's yield (macOS on Apple silicon, Linux on ARM). */
#if defined(__x86_64__) || defined(__i386__)
#define GC_PAUSE() __builtin_ia32_pause()
#elif defined(__aarch64__) || defined(__arm__)
#define GC_PAUSE() __asm__ __volatile__("yield")
#else
#define GC_PAUSE() ((void)0)
#endif
#endif
/* The collector copies alone at first; once it has copied WAKE_AFTER objects in a collection the helpers join (a small
   collection does not pay for waking them). */
#define WAKE_AFTER 2048
static volatile int copy_threads;  /* threads copying now */
static int copy_parallel, helpers_awake;
static void **volatile shared_work;
static volatile size_t shared_count;
static size_t shared_capacity;
static volatile long idle_workers;
static int pool_generation, pool_pending;
#ifdef LARVA_DIAGNOSTICS
static int gc_threads_setting;     /* LARVA_GC_THREADS: how many threads copy (1: the collector alone) */
#else
enum { gc_threads_setting = 0 };
#endif

/* An old slot of `size_class` for a promotion: from the thread's cache, refilled from the free list or the newest chunk. */
static char *worker_slot(GcWorker *w, uint32_t size_class) {
    char *slot = w->slots[size_class];
    if (!slot) {
        /* One chunk's free slots, or slots never used yet: taken under the lock, linked outside it. */
        LOCK(gc_alloc_lock);
        slot = take_free_list(size_class);
        Chunk *chunk = NULL;
        uint32_t first = 0, count = 0;
        if (!slot) {
            chunk = current_chunk[size_class];
            if (!chunk || chunk->bump == chunk->count)
                chunk = current_chunk[size_class] = new_chunk(size_class);
            first = chunk->bump;
            count = chunk->count - first < LOCAL_SLOTS ? chunk->count - first : LOCAL_SLOTS;
            chunk->bump += count;
        }
        UNLOCK(gc_alloc_lock);
        for (uint32_t i = 0; i < count; i++) {
            char *taken = chunk_slot(chunk, first + count - 1 - i);
            ((GcHeader *)taken)->domain = SLOT_FREE;
            *(char **)taken = slot;
            slot = taken;
        }
    }
    w->slots[size_class] = *(char **)slot;
    return slot;
}

/* An old home for a young object being promoted: its header written, its payload for the copy to fill. */
static void *worker_promote(GcWorker *w, const LarvaType *type, int64_t payload) {
    int64_t total = total_bytes(payload);
    if (total > SMALL_MAX || small_disabled || custom_allocate) {
        LOCK(gc_alloc_lock);
        void *made = old_allocate(type, payload);
        UNLOCK(gc_alloc_lock);
        return made;
    }
    if (!classes_ready)
        init_classes();
    char *slot = worker_slot(w, class_of_units[(total + 15) / 16]);
    GcHeader *header = (GcHeader *)slot;
    memset(header, 0, GC_HEADER);
    header->type = type;
    header->domain = (int8_t)(type->flags >> 8);
    header->age = AGE_OLD;
    w->live++;
    return slot + GC_HEADER;
}

/* A copy another thread's copy beat: its slot goes back. */
static void worker_unpromote(GcWorker *w, void *copy, int64_t payload) {
    int64_t total = total_bytes(payload);
    if (total > SMALL_MAX || small_disabled || custom_allocate) {
        LOCK(gc_alloc_lock);
        gc_free(copy);
        UNLOCK(gc_alloc_lock);
        return;
    }
    GcHeader *header = header_of(copy);
    uint32_t size_class = class_of_units[(total + 15) / 16];
    header->domain = SLOT_FREE;
    *(char **)header = w->slots[size_class];
    w->slots[size_class] = (char *)header;
    w->live--;
}

/* The payload size of a young object of `type` (read once: the header may be changing). */
static int64_t young_payload(const LarvaType *type, const GcHeader *header) {
    if (type->flags & (TYPE_ARRAY | TYPE_TRAILING)) {
        int64_t length = *(const int64_t *)((const char *)header + GC_HEADER + ((type->flags & TYPE_TRAILING) ? type->size - 8 : 0));
        return (int64_t)type->size + (length > 0 ? length : 0) * (int64_t)type->stride;
    }
    return type->size;
}

static void share_work(GcWorker *w);

static void wake_helpers(void) {
    if (helpers_awake || !copy_parallel || gc_worker_count <= 1)
        return;
    helpers_awake = 1;
    idle_workers = 0;
    copy_threads = gc_worker_count;
    LOCK(gc_pool_lock);
    pool_pending = gc_worker_count - 1;
    pool_generation++;
    WAKE_ALL(gc_pool_start);
    UNLOCK(gc_pool_lock);
}

/* Something for this thread to scan: a copy, an old object, or (bit 0) a large object's dirty cards. */
static void push_work(GcWorker *w, void *item) {
    push_pointer(&w->stack, &w->count, &w->capacity, item);
    if (copy_threads > 1 && w->count >= SHARE_AT && idle_workers > 0 && shared_count == 0)
        share_work(w);
}

/* Half of a thread's stack (the oldest entries: the larger parts of what is left) to the shared list. */
static void share_work(GcWorker *w) {
    LOCK(gc_share_lock);
    size_t half = w->count / 2;
    for (size_t i = 0; i < half; i++)
        push_pointer((void ***)&shared_work, (size_t *)&shared_count, &shared_capacity, w->stack[i]);
    memmove(w->stack, w->stack + half, (w->count - half) * sizeof(void *));
    w->count -= half;
    UNLOCK(gc_share_lock);
}

static int take_shared(GcWorker *w) {
    if (shared_count == 0)
        return 0;
    LOCK(gc_share_lock);
    size_t take = shared_count < TAKE_AT_MOST ? shared_count : TAKE_AT_MOST;
    for (size_t i = 0; i < take; i++)
        push_pointer(&w->stack, &w->count, &w->capacity, shared_work[--shared_count]);
    UNLOCK(gc_share_lock);
    return take > 0;
}

/* A slot that holds a handle: a young object it names is copied out (once), and the slot updated. */
static void evacuate(void **slot) {
    GcWorker *w = gc_worker;
    w->evacuated++;
    void *target = *slot;
    if (!in_nursery(target))
        return;
    size_t index = (size_t)((char *)target - nursery_low) / NURSERY_BLOCK;
    if (nursery_blocks[index].state != BLOCK_ACTIVE)
        return;
    GcHeader *header = header_of(target);
    volatile int64_t *word = (volatile int64_t *)&header->type;
    int64_t seen = *word;
    if (seen & 1) {
        *slot = (void *)(seen & ~(int64_t)1);
        return;
    }
    if (header->flags & FLAG_PINNED)
        return;
    const LarvaType *type = (const LarvaType *)seen;
    int64_t payload = young_payload(type, header);
    void *copy = worker_promote(w, type, payload);
    GcHeader *moved = header_of(copy);
    memcpy(copy, target, (size_t)(payload < 8 ? 8 : payload));
    moved->refcount = header->refcount;
    moved->domain = header->domain;  /* its GC domain (and the uncounted bit) go with it: retain and release read them */
    moved->flags |= header->flags & FLAG_FINALIZER;
    int64_t before = cas_word(word, seen, (int64_t)copy | 1);
    if (before != seen) {
        worker_unpromote(w, copy, payload);
        *slot = (void *)(before & ~(int64_t)1);
        return;
    }
    header->refcount = (int32_t)payload;
    header->flags |= FLAG_FORWARDED;
    if (header->flags & FLAG_FINALIZER) {
        LOCK(gc_alloc_lock);
        Entry *e = table_find(&finalizers, (uintptr_t)target);
        if (e) {
            int64_t finalizer = e->value;
            table_remove(&finalizers, (uintptr_t)target);
            table_put(&finalizers, (uintptr_t)copy, finalizer, 0);
        }
        UNLOCK(gc_alloc_lock);
    }
    *slot = copy;
    w->promoted++;
    w->promoted_bytes += payload;
    if (w->promoted == WAKE_AFTER && w == &gc_workers[0])
        wake_helpers();
    if (!(type->flags & TYPE_LEAF))
        push_work(w, copy);  /* (a copy without handles has nothing to scan) */
}

static void evacuate_from(void *payload) { each_slot(payload, evacuate, NULL, NULL); }

/* A run of a large object's cards (the threads scan a big array's cards in parts). */
typedef struct {
    void *owner;
    size_t first, end;
} CardRun;
#define CARDS_PER_RUN 64
static CardRun *card_runs;
static size_t card_run_count, card_run_capacity;

/* The handle slots of a large object's dirty cards in [first, end). */
static void evacuate_cards(void *owner, size_t first_card, size_t end_card) {
    GcHeader *header = header_of(owner);
    LargeInfo *info = large_info(header);
    if (!info->cards)
        return;
    const LarvaType *type = header->type;
    size_t count = ((size_t)info->size + CARD - 1) / CARD;
    if (end_card > count)
        end_card = count;
    for (size_t card = first_card; card < end_card; card++) {
        if (!info->cards[card])
            continue;
        info->cards[card] = 0;
        gc_worker->evacuated++;
        int64_t from = (int64_t)card * CARD, to = from + CARD < info->size ? from + CARD : info->size;
        if (type->flags & TYPE_LEAF)
            continue;
        if (type->flags & TYPE_CONSERVATIVE)
            continue;  /* pinned through in the first pass */
        char *base = (char *)owner;
        if (type->flags & TYPE_ARRAY) {
            int64_t length = *(int64_t *)owner;
            int64_t first = from > (int64_t)type->size ? (from - (int64_t)type->size) / type->stride : 0;
            for (int64_t i = first; i < length && (int64_t)type->size + i * type->stride < to; i++)
                for (uint32_t k = 0; k < type->handles; k++)
                    evacuate((void **)(base + type->size + i * type->stride + type->offsets[k]));
        } else {
            for (uint32_t k = 0; k < type->handles; k++)
                if (type->offsets[k] >= from && type->offsets[k] < to)
                    evacuate((void **)(base + type->offsets[k]));
        }
    }
}

static void scan_work(void *item) {
    if ((uintptr_t)item & 1) {
        CardRun *run = &card_runs[(uintptr_t)item >> 1];
        evacuate_cards(run->owner, run->first, run->end);
    } else {
        evacuate_from(item);
    }
}

/* Scans until no thread has anything left: its own stack, then the shared list; idle, it waits for the others. */
static void copy_work(GcWorker *w) {
    for (;;) {
        while (w->count > 0)
            scan_work(w->stack[--w->count]);
        if (take_shared(w))
            continue;
        if (copy_threads <= 1)
            return;
        cas_add(&idle_workers, 1);
        for (;;) {
            if (shared_count > 0) {
                cas_add(&idle_workers, -1);
                if (take_shared(w))
                    break;
                cas_add(&idle_workers, 1);
                continue;
            }
            if (idle_workers >= copy_threads)
                return;
            GC_PAUSE();
        }
    }
}

static void gc_helper_loop(GcWorker *w) {
    gc_worker = w;
    int seen = 0;
    for (;;) {
        LOCK(gc_pool_lock);
        while (pool_generation == seen)
            WAIT(gc_pool_start, gc_pool_lock);
        seen = pool_generation;
        UNLOCK(gc_pool_lock);
        copy_work(w);
        LOCK(gc_pool_lock);
        if (--pool_pending == 0)
            WAKE_ALL(gc_pool_done);
        UNLOCK(gc_pool_lock);
    }
}

#ifdef _WIN32
static DWORD WINAPI gc_helper(void *argument) { gc_helper_loop((GcWorker *)argument); return 0; }
#else
static void *gc_helper(void *argument) { gc_helper_loop((GcWorker *)argument); return NULL; }
#endif

/* The copying threads, made at the first minor collection: half the processors (hyperthreads share a core's cache). */
static void start_gc_workers(void) {
    if (gc_worker_count)
        return;
    lock_init(&gc_share_lock);
    lock_init(&gc_alloc_lock);
    lock_init(&gc_pool_lock);
#ifdef _WIN32
    SYSTEM_INFO system;
    GetSystemInfo(&system);
    int processors = (int)system.dwNumberOfProcessors;
#else
    int processors = (int)sysconf(_SC_NPROCESSORS_ONLN);
#endif
    int wanted = gc_threads_setting > 0 ? gc_threads_setting : processors / 2;
    if (gc_threads_setting <= 0 && wanted > GC_WORKERS_DEFAULT)
        wanted = GC_WORKERS_DEFAULT;
    if (wanted < 1)
        wanted = 1;
    if (wanted > GC_WORKERS_MAX)
        wanted = GC_WORKERS_MAX;
    gc_worker_count = 1;
    for (int i = 1; i < wanted; i++) {
#ifdef _WIN32
        HANDLE thread = CreateThread(NULL, 0, gc_helper, &gc_workers[i], 0, NULL);
        if (!thread)
            break;
        CloseHandle(thread);
#else
        pthread_t thread;
        if (pthread_create(&thread, NULL, gc_helper, &gc_workers[i]) != 0)
            break;
        pthread_detach(thread);
#endif
        gc_worker_count++;
    }
}

/*
 * Copies what the stacks of the threads hold now (and what it reaches) with every copying thread; then the counts of
 * each go into the collector's. `parallel` 0: the collector alone (the few objects kept for their finalizers).
 */
static void copy_all(int parallel) {
    GcWorker *main = &gc_workers[0];
    gc_worker = main;
    copy_parallel = parallel;
    helpers_awake = 0;
    copy_threads = 1;
    copy_work(main);
    if (helpers_awake) {
        LOCK(gc_pool_lock);
        while (pool_pending > 0)
            WAIT(gc_pool_done, gc_pool_lock);
        UNLOCK(gc_pool_lock);
    }
    copy_threads = 1;
    for (int i = 0; i < gc_worker_count; i++) {
        GcWorker *w = &gc_workers[i];
        promoted += w->promoted;
        promoted_bytes += w->promoted_bytes;
        gc_live += w->live;
        slots_evacuated += w->evacuated;
        w->promoted = w->promoted_bytes = w->live = w->evacuated = 0;
    }
}

/* The slots the threads took and did not use stay theirs for the next collection (free, SLOT_FREE in the header):
   giving them back would walk them. */
static void return_worker_slots(void) {}

/* The conservative words of a large object's dirty cards (first pass: what they point at stays). */
static void pin_cards(void *owner) {
    GcHeader *header = header_of(owner);
    LargeInfo *info = large_info(header);
    if (!info->cards || !(header->type->flags & TYPE_CONSERVATIVE))
        return;
    size_t count = ((size_t)info->size + CARD - 1) / CARD;
    for (size_t card = 0; card < count; card++) {
        if (!info->cards[card])
            continue;
        int64_t from = (int64_t)card * CARD, length = info->size - from < CARD ? info->size - from : CARD;
        pin_words((const uint8_t *)owner + from, length);
    }
}

static void **run_after;
static size_t run_after_count, run_after_capacity;

/*
 * A minor collection. First every ambiguous root (the stack and registers, heap cells and the cells of globals, pins, and
 * the old conservative objects remembered or with dirty cards) pins the young objects it points into; then the remembered
 * old objects, the dirty cards and the pinned objects are scanned by their types, copying every young object they reach
 * out of the nursery (and what those reach). Dead young objects with a finalizer are kept the same way, their finalizers
 * run after. Blocks without pinned objects are zeroed and free; the others stay, with their pinned objects, as old.
 */
static void collect_minor(int walk_stack) {
    collecting++;
    close_current_block();
    promoted = promoted_bytes = 0;
    int64_t phase = stats_enabled ? now_ns() : 0;
    if (walk_stack)
        scan_stacks(pin_ambiguous);
    for (size_t i = 0; i < live.capacity; i++) {
        Entry *e = &live.entries[i];
        if (e->key > 1 && (e->kind == KIND_ROOT || e->kind == KIND_PAYLOAD || e->kind == KIND_HEAP))
            pin_words((const uint8_t *)e->key, e->value);
    }
    scan_pins(pin_ambiguous);
    for (size_t i = 0; i < remembered_count; i++) {
        GcHeader *header = header_of(remembered[i]);
        if (header->type->flags & TYPE_CONSERVATIVE)
            pin_words((const uint8_t *)remembered[i], payload_bytes(header));
    }
    for (size_t i = 0; i < carded_count; i++)
        pin_cards(carded[i]);
    if (stats_enabled) {
        int64_t at = now_ns();
        minor_roots_ns += at - phase;
        phase = at;
    }
    /* Pinned objects first (the queue holds them now), then everything the old generation points at: dealt among the
       collector's stack (the helpers take from it once they join). */
    start_gc_workers();
    GcWorker *first = &gc_workers[0];
    for (size_t i = 0; i < copy_count; i++)
        push_pointer(&first->stack, &first->count, &first->capacity, copy_queue[i]);
    copy_count = 0;
    for (size_t i = 0; i < remembered_count; i++) {
        GcHeader *header = header_of(remembered[i]);
        if (header->age != AGE_REMEMBERED)
            continue;
        header->age = AGE_OLD;
        remembered_scanned++;
        if (!(header->type->flags & TYPE_CONSERVATIVE))
            push_pointer(&first->stack, &first->count, &first->capacity, remembered[i]);
    }
    /* A large object's dirty cards in runs (an index into card_runs, tagged with bit 0): parts the threads share. */
    card_run_count = 0;
    for (size_t i = 0; i < carded_count; i++) {
        GcHeader *header = header_of(carded[i]);
        header->flags &= (uint8_t)~FLAG_CARDED;
        LargeInfo *info = large_info(header);
        if (!info->cards)
            continue;
        size_t cards = ((size_t)info->size + CARD - 1) / CARD;
        for (size_t at = 0; at < cards; at += CARDS_PER_RUN) {
            if (card_run_count == card_run_capacity) {
                card_run_capacity = card_run_capacity ? card_run_capacity * 2 : 256;
                card_runs = (CardRun *)realloc(card_runs, card_run_capacity * sizeof(CardRun));
                if (!card_runs)
                    fail_alloc();
            }
            card_runs[card_run_count].owner = carded[i];
            card_runs[card_run_count].first = at;
            card_runs[card_run_count].end = at + CARDS_PER_RUN;
            push_pointer(&first->stack, &first->count, &first->capacity, (void *)(card_run_count << 1 | 1));
            card_run_count++;
        }
    }
    /* Handles (objects other languages hold): precise roots, their slots updated where their objects go. */
    if (handle_live > 0) {
        gc_worker = &gc_workers[0];
        each_handle(evacuate);
    }
    if (stats_enabled)
        minor_cards_ns += now_ns() - phase;
    copy_all(1);
    for (;;) {
        /* Young objects with a finalizer that nothing reached: kept (with what they reach), their finalizers run after. */
        int kept = 0;
        for (size_t i = 0; i < young_finalizable_count; i++) {
            void *object = young_finalizable[i];
            GcHeader *header = header_of(object);
            if (header->flags & FLAG_FORWARDED)
                continue;  /* reached: old now (its finalizer entry moved with it) */
            if (header->flags & FLAG_PINNED)
                continue;  /* reached too: old where it is once its block is retained (below); its entry in `finalizers`
                              stays at the same address, and a major collection finalizes it when it dies. Kept here it
                              would look dead at the next minor collection and be finalized alive. */
            void *slot = object;
            gc_worker = &gc_workers[0];
            evacuate(&slot);
            push_pointer(&run_after, &run_after_count, &run_after_capacity, slot);
            kept = 1;
        }
        young_finalizable_count = 0;  /* every entry was copied out, pinned in place, or kept for its finalizer */
        if (!kept)
            break;
        copy_all(0);
    }
    return_worker_slots();
    if (stats_enabled) {
        int64_t at = now_ns();
        minor_copy_ns += at - phase;
        phase = at;
    }
    /* The blocks: zeroed and free, or kept with their pinned objects (old from now on). */
    int64_t young_bytes = 0;
    for (size_t i = 0; i < active_count; i++) {
        size_t index = active_blocks[i];
        NurseryBlock *block = &nursery_blocks[index];
        char *base = block_start(index);
        young_bytes += block->used;
        if (stats_enabled) {
            for (uint32_t at = 0; at < block->used;) {
                GcHeader *header = (GcHeader *)(base + at);
                allocations++;
                if (!(header->flags & (FLAG_FORWARDED | FLAG_PINNED)))
                    collected++, frees++;
                at += (uint32_t)total_bytes(payload_bytes(header));
            }
        }
        if (block->pinned) {
            block->state = BLOCK_RETAINED;
            retained_blocks++;
            /* The whole block leaves the nursery's reserve: it weighs on the old generation (and so on when the next major
               collection, the only thing that frees it, is due), however little of it the pinned objects take. */
            old_bytes += NURSERY_BLOCK;
            for (uint32_t at = 0; at < block->used;) {
                GcHeader *header = (GcHeader *)(base + at);
                if (header->flags & FLAG_PINNED) {
                    header->flags &= (uint8_t)~FLAG_PINNED;
                    header->age = AGE_OLD;
                    gc_live++;
                }
                at += (uint32_t)total_bytes(payload_bytes(header));
            }
        } else {
            block->dirty = block->used;
            block->state = BLOCK_FREE;
            block->used = 0;
            free_blocks[free_block_count++] = index;
        }
        block->pinned = 0;
    }
    active_count = 0;
    forget_walks();
    if (stats_enabled)
        minor_blocks_ns += now_ns() - phase;
    remembered_count = 0;
    carded_count = 0;
    /* Most of the nursery survived: a larger one collects less often; almost nothing did for long: back toward the smallest
       (in the caches). */
    if (young_bytes > 0) {
        if (promoted_bytes * 2 > young_bytes) {
            nursery_quiet = 0;
            if (nursery_target < NURSERY_MAX)
                nursery_target *= 2;
        } else if (promoted_bytes * 64 < young_bytes) {
            if (++nursery_quiet >= NURSERY_QUIET_RUN && nursery_target > NURSERY_MIN) {
                nursery_target /= 2;
                nursery_quiet = 0;
            }
        } else {
            nursery_quiet = 0;
        }
    }
    /* When each one ends, whatever the threads: the next one measures from here. */
    int64_t now = now_ns(), since = now - last_minor_ns;
    last_minor_ns = now;
    if (threads_alive > NURSERY_SHARE_MIN) {
        if (since < NURSERY_OFTEN && nursery_share < NURSERY_SHARE_MAX)
            nursery_share *= 2;
        else if (since > NURSERY_SELDOM && nursery_share > NURSERY_SHARE_MIN)
            nursery_share /= 2;
    }
    collections++;
    minors++;
    since_collection = 0;
    bytes_since = 0;
    promoted_total += promoted;
    old_bytes += promoted_bytes;
    old_objects += promoted;
    if (old_bytes > major_bytes || old_objects > major_objects)
        major_due = 1;
    collecting--;
}

/* ── Major collection ───────────────────────────────────────────── */

/*
 * A major collection: first a minor one (the nursery is empty after it, but for retained blocks), then a mark-sweep of the
 * old generation: chunk slots, large objects, retained blocks (freed once nothing in them is alive) and heap cells.
 */
static void collect_major(int walk_stack) {
    /* Young objects are copied out (or pinned) first, whatever the mode now: marking knows only the old generation. */
    if (active_count > 0 || current_block != (size_t)-1)
        collect_minor(walk_stack);
    collecting++;
    close_current_block();
    load_stack_maps();
    index_large();
    if (walk_stack)
        scan_stacks(consider_ambiguous);
    /* Roots besides the stack: the cells of globals, in-flight exceptions, objects an open region owns, pins. */
    for (size_t i = 0; i < live.capacity; i++) {
        Entry *e = &live.entries[i];
        if (e->key <= 1)
            continue;
        if (e->kind == KIND_ROOT || e->kind == KIND_PAYLOAD)
            scan_ambiguous((const uint8_t *)e->key, e->value);
    }
    for (size_t r = 0; regions_used && r < region_count; r++)
        for (size_t i = 0; i < regions[r].count; i++)
            if (region_member(regions[r].objects[i], regions[r].id))
                consider_ambiguous((uintptr_t)regions[r].objects[i]);
    for (size_t r = 0; regions_used && r < closing_count; r++)
        for (size_t i = 0; i < closing_regions[r].count; i++)
            if (region_member(closing_regions[r].objects[i], closing_regions[r].id))
                consider_ambiguous((uintptr_t)closing_regions[r].objects[i]);
    scan_pins(consider_ambiguous);
    each_handle(mark_slot);
    drain_marks();
    /* Unreachable objects with a finalizer survive this collection (with what they reach): their finalizers run after
       the sweep, and a later collection frees them once they are unreachable again. */
    size_t pending = 0, pending_capacity = 0;
    void **to_finalize = NULL;
    for (size_t i = 0; finalizers_used && i < finalizers.capacity; i++) {
        Entry *e = &finalizers.entries[i];
        if (e->key <= 1)
            continue;
        GcHeader *header = header_of((void *)e->key);
        if (!header->mark && !(header->flags & FLAG_REGION)) {
            if (pending == pending_capacity) {
                pending_capacity = pending_capacity ? pending_capacity * 2 : 64;
                to_finalize = (void **)realloc(to_finalize, pending_capacity * sizeof(void *));
                if (!to_finalize)
                    fail_alloc();
            }
            to_finalize[pending++] = (void *)e->key;
        }
    }
    for (size_t i = 0; i < pending; i++)
        mark_object(header_of(to_finalize[i]));
    drain_marks();
    /* Remembered and carded objects go back to plain old ones: the next store into them passes the barrier again (a major
       collection without a minor one before it, when the nursery was empty, would otherwise leave them unseen). Before the
       sweep: a remembered object that dies in it is freed memory afterwards, which must not be written. */
    for (size_t i = 0; i < remembered_count; i++) {
        GcHeader *header = header_of(remembered[i]);
        if (header->age == AGE_REMEMBERED)
            header->age = AGE_OLD;
    }
    for (size_t i = 0; i < carded_count; i++)
        header_of(carded[i])->flags &= (uint8_t)~FLAG_CARDED;
    remembered_count = 0;
    carded_count = 0;
    /* Sweep (objects in an open arena region belong to it, not to the collector). */
    int64_t survived = 0;
    for (size_t i = 0; i < live.capacity; i++) {
        Entry *e = &live.entries[i];
        if (e->key > 1 && e->kind == KIND_HEAP) {
            /* A cell nothing reaches: its owner is gone. */
            if (e->mark) {
                e->mark = 0;
                survived += e->value;
            } else {
                void *cell = (void *)e->key;
                if (stress || quarantine)
                    memset(cell, 0xDD, (size_t)e->value);
                table_remove(&live, (uintptr_t)cell);
                if (!quarantine)
                    larva_aligned_free(cell);
                frees++;
                collected_cells++;
            }
            continue;
        }
        if (e->key <= 1 || e->kind != KIND_GC)
            continue;
        GcHeader *header = header_of((void *)e->key);
        if (header->mark) {
            header->mark = 0;
            header->age = AGE_OLD;
            header->flags &= (uint8_t)~FLAG_CARDED;
            survived += e->value;
        } else if (!(header->flags & FLAG_REGION)) {
            if (stress || quarantine)
                memset((void *)e->key, 0xDD, (size_t)e->value);
            if (quarantine) {
                table_remove(&live, (uintptr_t)e->key);
                gc_live--;
                frees++;
            } else {
                gc_free((void *)e->key);
            }
            collected++;
        }
    }
    for (size_t c = 0; c < chunk_count; c++) {
        for (uint32_t s = 0; s < chunks[c]->bump; s++) {
            GcHeader *header = (GcHeader *)chunk_slot(chunks[c], s);
            if (header->domain == SLOT_FREE)
                continue;
            if (header->mark) {
                header->mark = 0;
                header->age = AGE_OLD;
                survived += chunks[c]->block;
            } else if (!(header->flags & FLAG_REGION)) {
                if (stress || quarantine)
                    memset((char *)header + GC_HEADER, 0xDD, (size_t)chunks[c]->block - GC_HEADER);
                gc_free((char *)header + GC_HEADER);
                collected++;
            }
        }
    }
    /* Retained nursery blocks: kept while an object in them lives (its unmarked neighbours stay as they are). */
    for (size_t index = 0; index < nursery_used_blocks; index++) {
        NurseryBlock *block = &nursery_blocks[index];
        if (block->state != BLOCK_RETAINED)
            continue;
        char *base = block_start(index);
        int alive = 0;
        for (uint32_t at = 0; at < block->used;) {
            GcHeader *header = (GcHeader *)(base + at);
            if (header->mark) {
                header->mark = 0;
                alive = 1;
            } else if (header->age == AGE_OLD && !(header->flags & FLAG_FORWARDED)) {
                /* A pinned object that died. */
                header->age = AGE_YOUNG;
                gc_live--;
                collected++;
                frees++;
            }
            at += (uint32_t)total_bytes(payload_bytes(header));
        }
        if (!alive) {
            block->dirty = block->used;
            block->state = BLOCK_FREE;
            block->used = 0;
            free_blocks[free_block_count++] = index;
            retained_blocks--;
        } else {
            survived += NURSERY_BLOCK;  /* what a kept block costs: the whole block, not its pinned objects */
        }
    }
    forget_walks();
    collections++;
    majors++;
    since_collection = 0;
    bytes_since = 0;
    live_bytes = survived;
    /* Every survivor is old; the cards and remembered objects start over. */
    for (size_t i = 0; i < live.capacity; i++) {
        Entry *e = &live.entries[i];
        if (e->key > 1 && e->kind == KIND_GC) {
            GcHeader *header = header_of((void *)e->key);
            if ((header->flags & FLAG_LARGE) && large_info(header)->cards)
                memset(large_info(header)->cards, 0, ((size_t)large_info(header)->size + CARD - 1) / CARD);
        }
    }
    old_bytes = survived;
    old_objects = gc_live;
    /* The next major collection waits until the old generation doubles: its work per allocation stays bounded. */
    major_bytes = survived * 2 > ((int64_t)64 << 20) ? survived * 2 : ((int64_t)64 << 20);
    major_objects = gc_live * 2 > (1 << 20) ? gc_live * 2 : (1 << 20);
    major_due = 0;
    /* Without generations: the next collection waits for as many allocations as there are live objects. */
    if (!fixed_threshold)
        threshold = gc_live * 2 > 4096 ? gc_live * 2 : 4096;
    collecting--;
    custom_asked = -1;
    if (collecting == 0) {
        for (size_t i = 0; i < custom_pending_count; i++)
            release_custom(custom_pending[i]);
        custom_pending_count = 0;
    }
    for (size_t i = 0; i < pending; i++)
        if (is_gc(to_finalize[i]))
            finalize(to_finalize[i]);
    free(to_finalize);
}

/* Whether minor collections may run: not while the program's own collector, arena regions, a fixed threshold or quarantine
   change how objects live and die. */
#ifdef LARVA_DIAGNOSTICS
static int generations_off;  /* LARVA_GC_GENERATIONS=0: every collection is major (to compare) */
#else
enum { generations_off = 0 };
#endif

static int generational(void) {
    return !generations_off && !fixed_threshold && !quarantine && !custom_poll && !custom_allocate && !regions_used && !in_custom;
}

/* LARVA_GC_VERIFY: after every collection, no old object may point at a young or a dead object. */
#ifdef LARVA_DIAGNOSTICS
static int verify;
#else
enum { verify = 0 };
#endif
static void *verify_owner;
static int verify_major;

static void verify_slot(void **slot) {
    void *target = *slot;
    if (!target || !in_nursery(target))
        return;
    size_t index = (size_t)((char *)target - nursery_low) / NURSERY_BLOCK;
    GcHeader *header = header_of(target);
    if (nursery_blocks[index].state == BLOCK_RETAINED && header->age != AGE_YOUNG && !(header->flags & FLAG_FORWARDED))
        return;
    fprintf(stderr, "larva verify (%s): object %p (type size %u flags %u) slot +%lld -> %p in block %zu state %d (age %d flags %d)\n",
        verify_major ? "major" : "minor", verify_owner, header_of(verify_owner)->type->size, header_of(verify_owner)->type->flags,
        (long long)((char *)slot - (char *)verify_owner), target, index, nursery_blocks[index].state, header->age, header->flags);
    {
        GcHeader *owner = header_of(verify_owner);
        fprintf(stderr, "  owner: age %d flags %d in nursery %d, handles at", owner->age, owner->flags, in_nursery(verify_owner));
        for (uint16_t h = 0; h < owner->type->handles; h++)
            fprintf(stderr, " +%u", owner->type->offsets[h]);
        fprintf(stderr, "; collections %lld (minor %lld), threads alive %lld\n", (long long)collections, (long long)minors, (long long)threads_alive);
    }
    abort();
}

static void verify_object(void *object) {
    verify_owner = object;
    each_slot(object, verify_slot, NULL, NULL);
}

static void verify_heap(int major) {
    verify_major = major;
    for (size_t c = 0; c < chunk_count; c++)
        for (uint32_t s = 0; s < chunks[c]->bump; s++) {
            GcHeader *header = (GcHeader *)chunk_slot(chunks[c], s);
            if (header->domain != SLOT_FREE && header->type)
                verify_object((char *)header + GC_HEADER);
        }
    for (size_t i = 0; i < live.capacity; i++) {
        Entry *e = &live.entries[i];
        if (e->key > 1 && e->kind == KIND_GC)
            verify_object((void *)e->key);
    }
    for (size_t index = 0; index < nursery_used_blocks; index++) {
        NurseryBlock *block = &nursery_blocks[index];
        if (block->state != BLOCK_RETAINED)
            continue;
        for (uint32_t at = 0; at < block->used;) {
            GcHeader *header = (GcHeader *)(block_start(index) + at);
            if (header->age != AGE_YOUNG && !(header->flags & FLAG_FORWARDED))
                verify_object((char *)header + GC_HEADER);
            at += (uint32_t)total_bytes(payload_bytes(header));
        }
    }
}

/* A collection: minor while generations apply and the old generation has room, else major. */
static void collect(int walk_stack) {
    int64_t start = now_ns();
    if (walk_stack && generational() && !nursery_disabled && !major_due && !collect_requested) {
        collect_minor(1);
        minor_ns += now_ns() - start;
        if (verify)
            verify_heap(0);
    } else {
        collect_major(walk_stack);
        major_ns += now_ns() - start;
        if (verify)
            verify_heap(1);
    }
    update_fast();
}

/* The finalizers of what the last collection found unreachable (outside the collection, other threads running). */
static void run_finalizers(void) {
    while (run_after_count > 0) {
        void *object = run_after[--run_after_count];
        finalize(object);
    }
}

static void threaded_poll(void);
static int collection_due(void);
static void run_finalizers(void);

/* Safepoint: collects when enough was allocated since the last collection (always under stress). */
LARVA_API void larva_poll(void) {
    if (threading) {
        threaded_poll();
        return;
    }
    poll_calls++;
    if (finalizing != 0 || in_custom)
        return;
    if (collection_due()) {
        collect(1);
        collect_requested = 0;
        run_finalizers();
    }
    update_poll_pending();
}

/* Whether this safepoint collects (asking the program's collector if it has one). */
static int collection_due(void) {
    int due;
    if (stress || collect_requested) {
        due = 1;
        /* Under stress, one collection in eight is major (the others test the generations). */
        static int64_t stressed;
        if (stress && !collect_requested && ++stressed % 8 == 0)
            major_due = 1;
    } else if (custom_poll) {
        /* The program's collector decides, asked again only once something was allocated since its last answer. */
        due = 0;
        if (since_collection != custom_asked) {
            in_custom++;
            due = custom_poll(since_collection, gc_live) != 0;
            in_custom--;
            custom_asked = due ? -1 : since_collection;
        }
    } else {
        due = allocation_due();
    }
    return due;
}

/* ── The collector (System.GC) ─────────────────────────────────────── */

LARVA_API void larva_gc_request(void) {
    collect_requested = 1;
    larva_poll_pending = 1;
}

LARVA_API int64_t larva_gc_collections(void) { return collections; }

/* Objects alive or not collected yet: the old ones, and those in the nursery (walked to count them). */
LARVA_API int64_t larva_gc_objects(void) {
    int64_t young = 0;
    int locked = rt_enter();
    for (size_t i = 0; i < active_count; i++) {
        refresh_block_used(active_blocks[i]);
        NurseryBlock *block = &nursery_blocks[active_blocks[i]];
        char *base = block_start(active_blocks[i]);
        for (uint32_t at = 0; at < block->used; young++)
            at += (uint32_t)total_bytes(payload_bytes((GcHeader *)(base + at)));
    }
    rt_leave(locked);
    return gc_live + young;
}

/* System.GC.Install: the program's own collector (null functions put the runtime's back; objects keep their memory's
   owner, so earlier objects still go back where they came from). */
LARVA_API void larva_gc_custom(void *allocate, void *release, void *poll) {
    custom_allocate = (void *(*)(uint64_t))allocate;
    custom_release = (void (*)(void *))release;
    custom_poll = (int32_t (*)(int64_t, int64_t))poll;
    custom_asked = -1;
    update_fast();
    update_poll_pending();
}

#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
/* ── Interop (System.Runtime.InteropServices) ──────────────────────── */

/* Native memory for C (Marshal.AllocHGlobal): zeroed, not managed by the collector. */
LARVA_API void *larva_mem_alloc(int64_t size) {
    void *block = calloc(1, size > 0 ? (size_t)size : 1);
    return block ? block : fail_alloc();
}

LARVA_API void larva_mem_free(void *block) { free(block); }

/* The old gc object (a chunk slot or a large object, never a young one) that `address` lies in, or NULL. Under the
   runtime's lock when threads exist (the large index is rebuilt here when a large object was made or freed since). */
static GcHeader *old_object_at(uintptr_t address) {
    if (address >= small_low && address < small_high) {
        uintptr_t base = address & ~(uintptr_t)(CHUNK - 1);
        if (!chunk_map[(base - small_low) / CHUNK])
            return NULL;
        Chunk *chunk = (Chunk *)base;
        uintptr_t offset = address - base;
        if (offset < CHUNK_DATA)
            return NULL;
        size_t slot = (offset - CHUNK_DATA) / chunk->block;
        if (slot >= chunk->bump)
            return NULL;
        GcHeader *header = (GcHeader *)chunk_slot(chunk, slot);
        return header->domain == SLOT_FREE ? NULL : header;
    }
    if (live.count == 0)
        return NULL;
    if (large_index_stale)
        index_large();
    if (large_count == 0 || address < large_starts[0] - GC_HEADER)
        return NULL;
    size_t low = 0, high = large_count;
    while (high - low > 1) {
        size_t middle = (low + high) / 2;
        if (large_starts[middle] - GC_HEADER <= address)
            low = middle;
        else
            high = middle;
    }
    return address <= large_ends[low] ? header_of((void *)large_starts[low]) : NULL;
}

/* The object this thread pinned that `address` lies in, or NULL. */
static char *pinned_around(uintptr_t address) {
    LarvaThread *me = this_thread ? this_thread : &main_record;
    for (size_t i = me->pin_count; i > 0; i--) {
        char *pinned = (char *)me->pins[i - 1];
        if (pinned && address >= (uintptr_t)pinned && address < (uintptr_t)pinned + (uintptr_t)payload_bytes(header_of(pinned)))
            return pinned;
    }
    return NULL;
}

/* `count` bytes from `source` to `target` (the ranges may overlap). A copy into an old gc object that holds handles is a
   store of handles into it: the generational write barrier applies (the object is remembered, or its cards marked), or a
   minor collection would leave the copied handles pointing into the nursery. A copy into a young object, into memory
   that is no gc object, or into an object without handles costs the lookup only. */
LARVA_API void larva_mem_copy(void *target, const void *source, int64_t count) {
    if (count <= 0)
        return;
    memmove(target, source, (size_t)count);
    if (!nursery_high || in_nursery(target))
        return;
    /* What the copy writes into is what its caller borrows, so this thread pinned it: found there without the lock, nor the
       index of the large objects, which a program that makes one before each copy would rebuild every time. */
    char *owner = pinned_around((uintptr_t)target);
    if (owner && !(header_of(owner)->type->flags & TYPE_CONSERVATIVE) && header_of(owner)->type->handles <= 0)
        return;
    int locked = rt_enter();
    GcHeader *header = owner ? header_of(owner) : old_object_at((uintptr_t)target);
    if (header && header->age == AGE_OLD && ((header->type->flags & TYPE_CONSERVATIVE) || header->type->handles > 0))
        gc_wb_unlocked((char *)header + GC_HEADER, target, count);
    rt_leave(locked);
}

/* The first `count` bytes of `left` and `right` compared as unsigned values: < 0, 0 or > 0. */
LARVA_API int64_t larva_mem_cmp(const void *left, const void *right, int64_t count) {
    return count > 0 ? (int64_t)memcmp(left, right, (size_t)count) : 0;
}

#ifndef _WIN32
#include <dlfcn.h>
#endif

/* The address of C function `name` in library `library` (both as a str: length, then UTF-16 units; "" is the program
   itself, with the libraries it is linked with except on Windows, where each has its name); stops the program when either is missing. */
LARVA_API int64_t larva_native_symbol(const int64_t *library, const int64_t *name) {
    char entry[512];
    const uint16_t *units = (const uint16_t *)(name + 1);
    int64_t length = name[0] < 511 ? name[0] : 511;
    for (int64_t i = 0; i < length; i++)
        entry[i] = (char)units[i];
    entry[length] = 0;
#ifdef _WIN32
    wchar_t file[1024];
    int64_t size = library[0] < 1023 ? library[0] : 1023;
    memcpy(file, library + 1, (size_t)size * 2);
    file[size] = 0;
    HMODULE module = GetModuleHandleW(size ? file : NULL);
    /* Next to the program or the system's own; Windows has SQLite under another name; and only then whatever program of
       the PATH has one. */
    if (!module)
        module = LoadLibraryExW(file, NULL, LOAD_LIBRARY_SEARCH_APPLICATION_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!module && lstrcmpiW(file, L"sqlite3.dll") == 0)
        module = LoadLibraryExW(L"winsqlite3.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!module)
        module = LoadLibraryW(file);
    if (!module) {
        fprintf(stderr, "larva: cannot load `%ls` (for `%s`): put it next to the program or on the PATH (a project copies it there with `lib: path/%ls` in its DEPS chunk)\n", file, entry, file);
        larva_exit(102);
    }
    void *address = (void *)GetProcAddress(module, entry);
    if (!address) {
        fprintf(stderr, "larva: `%s` not found in `%ls` (another version of the library?)\n", entry, file);
        larva_exit(102);
    }
#else
    char file[1024];
    int64_t size = library[0] < 1023 ? library[0] : 1023;
    const uint16_t *fileUnits = (const uint16_t *)(library + 1);
    for (int64_t i = 0; i < size; i++)
        file[i] = (char)fileUnits[i];
    file[size] = 0;
    void *module = dlopen(size ? file : NULL, RTLD_NOW);
    if (!module && strcmp(file, "sqlite3.dll") == 0) {
        module = dlopen("libsqlite3.so.0", RTLD_NOW);
        if (!module)
            module = dlopen("libsqlite3.dylib", RTLD_NOW);
    }
    if (!module) {
        fprintf(stderr, "larva: cannot load `%s` (for `%s`): %s (a project copies it next to the program with `lib: path/%s` in its DEPS chunk)\n", file, entry, dlerror(), file);
        larva_exit(102);
    }
    void *address = dlsym(module, entry);
    if (!address) {
        fprintf(stderr, "larva: `%s` not found in `%s` (another version of the library?)\n", entry, file);
        larva_exit(102);
    }
#endif
    return (int64_t)(intptr_t)address;
}

#pragma optimize("", on)

/* ── Code loaded at run time (Assembly.Load) ───────────────────────────
 * A program built for an open world (it calls Assembly.Load) runs on larva_rt.dll and publishes its ids at start: for
 * each type it numbered its typeid, for each class its class id and the end of its range, by portable name. A plugin
 * (a DLL built for that program's runtime) asks for the ids its code uses by the same names: what the program has, it
 * gets; what only the plugin has (its own types and classes) gets new ids, past LOADED_BASE, and each new class keeps
 * its base so `is` goes up from it (larva_class_is). The plugin's statics of the program's types are the program's: its
 * exported slots (`larva.shared.SIZE.HASH`) are set to the program's cells before it starts. */

#define LOADED_BASE (1 << 24)
#define LOADED_CLASSES 65536

typedef struct {
    char *name;
    int32_t kind;
    int32_t value;
} IdName;

static IdName *id_names;
static size_t id_name_count, id_name_capacity;
static int32_t loaded_parents[LOADED_CLASSES];
static int32_t loaded_class_count;
static int32_t next_loaded_type = LOADED_BASE;
static char *id_identity;
#ifdef _WIN32
static SRWLOCK id_lock = SRWLOCK_INIT;
#define ID_LOCK() AcquireSRWLockExclusive(&id_lock)
#define ID_UNLOCK() ReleaseSRWLockExclusive(&id_lock)
#else
static pthread_mutex_t id_lock = PTHREAD_MUTEX_INITIALIZER;
#define ID_LOCK() pthread_mutex_lock(&id_lock)
#define ID_UNLOCK() pthread_mutex_unlock(&id_lock)
#endif

/* What this needs of a C library, without one (programs link only Windows): a decimal number (a `-` first, then digits,
   after spaces) and the first of a byte. */
static int64_t id_number(const char *text, char **end) {
    while (*text == ' ')
        text++;
    int negative = *text == '-';
    if (negative)
        text++;
    int64_t value = 0;
    while (*text >= '0' && *text <= '9')
        value = value * 10 + (*text++ - '0');
    if (end)
        *end = (char *)text;
    return negative ? -value : value;
}

static const char *id_char(const char *text, char c, size_t length) {
    for (size_t i = 0; i < length; i++)
        if (text[i] == c)
            return text + i;
    return NULL;
}

static uint64_t id_hash(int32_t kind, const char *name, size_t length) {
    uint64_t hash = 1469598103934665603ULL ^ (uint64_t)kind;
    for (size_t i = 0; i < length; i++)
        hash = (hash ^ (uint8_t)name[i]) * 1099511628211ULL;
    return hash ? hash : 1;
}

/* The id of a name (open addressing over id_names; -1 when it is not there). */
static int32_t id_find(int32_t kind, const char *name, size_t length) {
    if (!id_name_capacity)
        return -1;
    size_t mask = id_name_capacity - 1;
    for (size_t i = (size_t)id_hash(kind, name, length) & mask;; i = (i + 1) & mask) {
        IdName *slot = &id_names[i];
        if (!slot->name)
            return -1;
        if (slot->kind == kind && strlen(slot->name) == length && memcmp(slot->name, name, length) == 0)
            return slot->value;
    }
}

static void id_put(int32_t kind, const char *name, size_t length, int32_t value) {
    if ((id_name_count + 1) * 2 > id_name_capacity) {
        size_t capacity = id_name_capacity ? id_name_capacity * 2 : 1024;
        IdName *old = id_names;
        size_t old_capacity = id_name_capacity;
        id_names = (IdName *)calloc(capacity, sizeof(IdName));
        id_name_capacity = capacity;
        id_name_count = 0;
        for (size_t i = 0; i < old_capacity; i++)
            if (old[i].name) {
                size_t mask = capacity - 1;
                size_t at = (size_t)id_hash(old[i].kind, old[i].name, strlen(old[i].name)) & mask;
                while (id_names[at].name)
                    at = (at + 1) & mask;
                id_names[at] = old[i];
                id_name_count++;
            }
        free(old);
    }
    size_t mask = id_name_capacity - 1;
    size_t at = (size_t)id_hash(kind, name, length) & mask;
    while (id_names[at].name) {
        if (id_names[at].kind == kind && strlen(id_names[at].name) == length && memcmp(id_names[at].name, name, length) == 0) {
            id_names[at].value = value;
            return;
        }
        at = (at + 1) & mask;
    }
    char *copy = (char *)malloc(length + 1);
    memcpy(copy, name, length);
    copy[length] = 0;
    id_names[at].name = copy;
    id_names[at].kind = kind;
    id_names[at].value = value;
    id_name_count++;
}

/* Whether class `id` (one the runtime gave a loaded class) is in [low, high): it, or a base of it. */
LARVA_API int64_t larva_class_is(int32_t id, int32_t low, int32_t high) {
    for (int steps = 0; steps < LOADED_CLASSES + 1; steps++) {
        if (id >= low && id < high)
            return 1;
        if (id < LOADED_BASE || id - LOADED_BASE >= loaded_class_count)
            return 0;
        id = loaded_parents[id - LOADED_BASE];
    }
    return 0;
}

/* The next line of a table (`text`: length, then UTF-8 bytes): its start and length, or 0 at the end. */
static int next_line(const char *text, size_t size, size_t *at, const char **line, size_t *length) {
    while (*at < size && (text[*at] == '\n' || text[*at] == '\r'))
        (*at)++;
    if (*at >= size)
        return 0;
    size_t start = *at;
    while (*at < size && text[*at] != '\n')
        (*at)++;
    *line = text + start;
    *length = *at - start;
    while (*length > 0 && (*line)[*length - 1] == '\r')
        (*length)--;
    return 1;
}

#ifdef _WIN32
/* The image a plugin's start runs for (set by larva_plugin_load around it), whose initial values its manifest gives. */
static HMODULE loading_plugin;
#endif

static int hex_digit(char c) {
    return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
}

/* A line `= larva.shared.SIZE.HASH HEX` of a table: a shared static's initial value (its bytes, little end first). Its
   cell, `image`'s, is made and set to it. A program's run before its entry; a plugin's only when the program has no
   such static (otherwise the plugin's slot is the program's cell, set already). */
static void shared_initial(const char *line, size_t length, int plugin) {
#ifdef _WIN32
    const char *symbol = line + 1;
    while (symbol < line + length && *symbol == ' ')
        symbol++;
    const char *space = id_char(symbol, ' ', length - (size_t)(symbol - line));
    if (!space || space - symbol >= 128)
        return;
    char name[128];
    memcpy(name, symbol, (size_t)(space - symbol));
    name[space - symbol] = 0;
    if (strlen(name) < 13 || memcmp(name, "larva.shared.", 13) != 0)
        return;
    int64_t size = id_number(name + 13, NULL);
    HMODULE program = GetModuleHandleW(NULL);
    HMODULE image = plugin ? loading_plugin : program;
    if (!image || size <= 0 || plugin && GetProcAddress(program, name))
        return;
    void **slot = (void **)GetProcAddress(image, name);
    if (!slot)
        return;
    uint8_t *cell = (uint8_t *)larva_global(slot, size);
    const char *hex = space + 1;
    size_t digits = length - (size_t)(hex - line);
    for (int64_t i = 0; i < size && (size_t)i * 2 + 1 < digits; i++) {
        int high = hex_digit(hex[i * 2]), low = hex_digit(hex[i * 2 + 1]);
        if (high < 0 || low < 0)
            break;
        cell[i] = (uint8_t)(high << 4 | low);
    }
#else
    (void)line; (void)length; (void)plugin;
#endif
}

/* The `=` lines of a table (see shared_initial), outside the ids' lock: making a cell takes the runtime's. */
static void shared_initials(const char *text, size_t size, int plugin) {
    size_t at = 0, length;
    const char *line;
    while (next_line(text, size, &at, &line, &length))
        if (line[0] == '=')
            shared_initial(line, length, plugin);
}

/* The program's ids (lines `kind id name`; a first line `# identity` names the runtime and library they are for), and
   the initial values of its shared statics (lines `= symbol bytes`). */
LARVA_API void larva_ids_publish(const int64_t *table) {
    const char *text = (const char *)(table + 1);
    size_t size = (size_t)table[0], at = 0, length;
    const char *line;
    shared_initials(text, size, 0);
    ID_LOCK();
    while (next_line(text, size, &at, &line, &length)) {
        if (line[0] == '=')
            continue;
        if (line[0] == '#') {
            size_t skip = length > 1 && line[1] == ' ' ? 2 : 1;
            free(id_identity);
            id_identity = (char *)malloc(length - skip + 1);
            memcpy(id_identity, line + skip, length - skip);
            id_identity[length - skip] = 0;
            continue;
        }
        char *end;
        int32_t kind = (int32_t)id_number(line, &end);
        int32_t value = (int32_t)id_number(end, &end);
        if (*end == ' ')
            end++;
        id_put(kind, end, length - (size_t)(end - line), value);
    }
    ID_UNLOCK();
}

/* A loaded class's id: the program's when it has that class, else a new one (its base first, named after `|`). */
static int32_t resolve_class(const char *name, size_t length) {
    const char *bar = id_char(name, '|', length);
    size_t own = bar ? (size_t)(bar - name) : length;
    int32_t id = id_find(1, name, own);
    if (id >= 0)
        return id;
    int32_t parent = bar ? id_find(1, bar + 1, length - own - 1) : 0;
    if (loaded_class_count >= LOADED_CLASSES)
        return 0;
    id = LOADED_BASE + loaded_class_count;
    loaded_parents[loaded_class_count++] = parent > 0 ? parent : 0;
    id_put(1, name, own, id);
    id_put(2, name, own, id + 1);
    return id;
}

/* A plugin's ids by its manifest (lines `slot kind name`, a class's `slot 1 name|base`, its bases' lines first with slot
   -1; a first line `# identity`), into `values` by slot: 0, or 3 when it was built for another runtime or library. */
LARVA_API int64_t larva_ids_resolve(const int64_t *manifest, int64_t *values) {
    const char *text = (const char *)(manifest + 1);
    size_t size = (size_t)manifest[0], at = 0, length;
    int32_t *out = (int32_t *)(values + 1);
    int64_t count = values[0];
    const char *line;
    int64_t result = 0;
    ID_LOCK();
    while (next_line(text, size, &at, &line, &length)) {
        if (line[0] == '=')
            continue;
        if (line[0] == '#') {
            size_t skip = length > 1 && line[1] == ' ' ? 2 : 1;
            if (!id_identity || strlen(id_identity) != length - skip || memcmp(id_identity, line + skip, length - skip) != 0) {
                result = 3;
                break;
            }
            continue;
        }
        char *end;
        int64_t slot = id_number(line, &end);
        int32_t kind = (int32_t)id_number(end, &end);
        if (*end == ' ')
            end++;
        const char *name = end;
        size_t name_length = length - (size_t)(end - line);
        int32_t id;
        if (kind == 1) {
            id = resolve_class(name, name_length);
        } else if (kind == 2) {
            const char *bar = id_char(name, '|', name_length);
            size_t own = bar ? (size_t)(bar - name) : name_length;
            id = id_find(2, name, own);
            if (id < 0)
                id = resolve_class(name, name_length) + 1;
        } else {
            id = id_find(0, name, name_length);
            if (id < 0) {
                id = next_loaded_type++;
                id_put(0, name, name_length, id);
            }
        }
        if (slot >= 0 && slot < count)
            out[slot] = id;
    }
    ID_UNLOCK();
    if (result == 0)
        shared_initials(text, size, 1);
    return result;
}

#ifdef _WIN32
/* Sets each slot a plugin exports for a static it shares with the program (`larva.shared.SIZE.HASH`) to the program's
   cell of that static (made now when the program has not used it yet). Statics the program does not have stay the
   plugin's own. */
static void bind_shared(HMODULE plugin) {
    uint8_t *base = (uint8_t *)plugin;
    IMAGE_DOS_HEADER *dos = (IMAGE_DOS_HEADER *)base;
    IMAGE_NT_HEADERS64 *nt = (IMAGE_NT_HEADERS64 *)(base + dos->e_lfanew);
    IMAGE_DATA_DIRECTORY directory = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
    if (!directory.VirtualAddress)
        return;
    IMAGE_EXPORT_DIRECTORY *exports = (IMAGE_EXPORT_DIRECTORY *)(base + directory.VirtualAddress);
    DWORD *names = (DWORD *)(base + exports->AddressOfNames);
    HMODULE program = GetModuleHandleW(NULL);
    for (DWORD i = 0; i < exports->NumberOfNames; i++) {
        const char *name = (const char *)(base + names[i]);
        if (strlen(name) < 13 || memcmp(name, "larva.shared.", 13) != 0)
            continue;
        int64_t size = id_number(name + 13, NULL);
        void **mine = (void **)GetProcAddress(plugin, name);
        void **theirs = (void **)GetProcAddress(program, name);
        if (mine && theirs && size > 0)
            *mine = larva_global(theirs, size);
    }
}
#endif

/* JavaScript (js.*): only a WebAssembly build reaches it; here each service stops the program. */
LARVA_API void larva_panic(int32_t code, int64_t a, int64_t b);
#define LARVA_NO_JS larva_panic(8, 0, 0)
LARVA_API int64_t larva_js_global(const int64_t *name) { (void)name; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_string(const int64_t *text) { (void)text; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_number(int64_t bits) { (void)bits; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_bool(int32_t value) { (void)value; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_get(int64_t handle, const int64_t *key) { (void)handle; (void)key; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_set(int64_t handle, const int64_t *key, int64_t value) { (void)handle; (void)key; (void)value; LARVA_NO_JS; return 0; }
LARVA_API void larva_js_arg(int64_t handle) { (void)handle; LARVA_NO_JS; }
LARVA_API int64_t larva_js_call(int64_t handle, const int64_t *name) { (void)handle; (void)name; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_new(int64_t handle) { (void)handle; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_kind(int64_t handle) { (void)handle; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_to_number(int64_t handle) { (void)handle; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_text(int64_t handle) { (void)handle; LARVA_NO_JS; return 0; }
LARVA_API void larva_js_text_take(int64_t transfer, int64_t *bytes) { (void)transfer; (void)bytes; LARVA_NO_JS; }
LARVA_API void larva_js_free(int64_t handle) { (void)handle; LARVA_NO_JS; }
LARVA_API int64_t larva_js_thrown(void) { LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_callback(void *code, void *environment) { (void)code; (void)environment; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_callback_count(void) { LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_callback_arg(int64_t index) { (void)index; LARVA_NO_JS; return 0; }
LARVA_API void larva_js_callback_return(int64_t handle) { (void)handle; LARVA_NO_JS; }
LARVA_API int64_t larva_js_same(int64_t a, int64_t b) { (void)a; (void)b; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_eval(const int64_t *code) { (void)code; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_has(int64_t handle, const int64_t *key) { (void)handle; (void)key; LARVA_NO_JS; return 0; }
LARVA_API int64_t larva_js_error_text(int64_t handle) { (void)handle; LARVA_NO_JS; return 0; }
LARVA_API void larva_js_callback_dispose(int64_t handle) { (void)handle; LARVA_NO_JS; }
LARVA_API int64_t larva_js_text_length(int64_t transfer) { (void)transfer; LARVA_NO_JS; return 0; }

/* Loads the plugin at `path` (length, then UTF-8 bytes) into this program: 0, or 1 it cannot be loaded, 2 it is not a
   Larva plugin, 3 it was built for another runtime or library, 4 its start failed. */
LARVA_API int64_t larva_plugin_load(const int64_t *path) {
#ifdef _WIN32
    int length = MultiByteToWideChar(CP_UTF8, 0, (const char *)(path + 1), (int)path[0], NULL, 0);
    wchar_t *file = (wchar_t *)calloc((size_t)length + 1, sizeof(wchar_t));
    if (!file)
        return 1;
    MultiByteToWideChar(CP_UTF8, 0, (const char *)(path + 1), (int)path[0], file, length);
    /* Searched from the plugin's own folder too (what it needs next to it): that takes its full path. */
    DWORD full_length = GetFullPathNameW(file, 0, NULL, NULL);
    wchar_t *full = full_length ? (wchar_t *)calloc(full_length + 1, sizeof(wchar_t)) : NULL;
    if (full && GetFullPathNameW(file, full_length + 1, full, NULL)) {
        free(file);
        file = full;
    } else {
        free(full);
    }
    BLOCKING_ENTER();
    HMODULE plugin = LoadLibraryExW(file, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    blocking_leave();
    free(file);
    if (!plugin)
        return 1;
    /* A plugin loaded before has started: its assembly is the program's already. */
    static HMODULE started[256];
    static int started_count;
    for (int i = 0; i < started_count; i++)
        if (started[i] == plugin) {
            FreeLibrary(plugin);
            return 0;
        }
    int64_t (*start)(void) = (int64_t (*)(void))GetProcAddress(plugin, "larva_plugin_start");
    if (!start) {
        FreeLibrary(plugin);
        return 2;
    }
    bind_shared(plugin);
    loading_plugin = plugin;
    int64_t result = start();
    loading_plugin = NULL;
    if (result == 3) {
        /* Nothing of it ran: it can go. A start that failed later may have left objects of its classes. */
        FreeLibrary(plugin);
        return 3;
    }
    if (result != 0)
        return 4;
    if (started_count < 256)
        started[started_count++] = plugin;
    return 0;
#else
    (void)path;
    return 1;
#endif
}
/* ── Output (the print intrinsics) ─────────────────────────────────── */

LARVA_API void larva_print_i64(int64_t value) { printf("%lld", (long long)value); }

LARVA_API void larva_print_u64(uint64_t value) { printf("%llu", (unsigned long long)value); }

/* The bits of an f64; up to 15 significant digits, as the VM prints. */
LARVA_API void larva_print_f64(int64_t bits) {
    double value;
    memcpy(&value, &bits, sizeof value);
    if (value != value)
        fputs("nan", stdout);
    else if (value > 1.7976931348623157e308)
        fputs("inf", stdout);
    else if (value < -1.7976931348623157e308)
        fputs("-inf", stdout);
    else
        printf("%.15g", value);
}

LARVA_API void larva_print_bool(int32_t value) { fputs(value ? "true" : "false", stdout); }

/* A str: its length (8 bytes), then UTF-16 code units, written as UTF-8. */
LARVA_API void larva_print_str(const int64_t *text) {
    const uint16_t *units = (const uint16_t *)(text + 1);
    for (int64_t i = 0; i < text[0]; i++) {
        uint32_t c = units[i];
        if (c >= 0xD800 && c < 0xDC00 && i + 1 < text[0] && units[i + 1] >= 0xDC00 && units[i + 1] < 0xE000)
            c = 0x10000 + ((c - 0xD800) << 10) + (units[++i] - 0xDC00);
        if (c < 0x80) {
            putchar((int)c);
        } else if (c < 0x800) {
            putchar((int)(0xC0 | c >> 6));
            putchar((int)(0x80 | (c & 0x3F)));
        } else if (c < 0x10000) {
            putchar((int)(0xE0 | c >> 12));
            putchar((int)(0x80 | (c >> 6 & 0x3F)));
            putchar((int)(0x80 | (c & 0x3F)));
        } else {
            putchar((int)(0xF0 | c >> 18));
            putchar((int)(0x80 | (c >> 12 & 0x3F)));
            putchar((int)(0x80 | (c >> 6 & 0x3F)));
            putchar((int)(0x80 | (c & 0x3F)));
        }
    }
}

LARVA_API void larva_print_line(void) { putchar('\n'); }

/* Text in UTF-8: its length (8 bytes), then the bytes, written as they are. */
LARVA_API void larva_print_utf8(const int64_t *text) { fwrite(text + 1, 1, (size_t)text[0], stdout); }

#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
/* ── Input and the command line ─────────────────────────────────── */

/* Text reaches the program as UTF-16 code units, read one at a time: the runtime never allocates the program's strings. */
typedef struct { uint16_t *units; int64_t length, capacity; } Units;

static void units_add(Units *text, uint16_t unit) {
    if (text->length == text->capacity) {
        text->capacity = text->capacity ? text->capacity * 2 : 64;
        text->units = (uint16_t *)realloc(text->units, (size_t)text->capacity * sizeof(uint16_t));
        if (!text->units) {
            fputs("larva: out of memory\n", stderr);
            larva_exit(1);
        }
    }
    text->units[text->length++] = unit;
}

/* Appends UTF-8 bytes as UTF-16 (a bad byte becomes U+FFFD). */
static void units_utf8(Units *text, const unsigned char *bytes, size_t count) {
    for (size_t i = 0; i < count;) {
        uint32_t c = bytes[i];
        int extra = c < 0x80 ? 0 : (c & 0xE0) == 0xC0 ? 1 : (c & 0xF0) == 0xE0 ? 2 : (c & 0xF8) == 0xF0 ? 3 : -1;
        if (extra < 0 || (extra > 0 && i + (size_t)extra >= count)) {
            units_add(text, 0xFFFD);
            i++;
            continue;
        }
        c = extra == 0 ? c : c & (0x3F >> extra);
        for (int k = 1; k <= extra; k++)
            c = c << 6 | (bytes[i + k] & 0x3F);
        i += (size_t)extra + 1;
        if (c >= 0x10000) {
            c -= 0x10000;
            units_add(text, (uint16_t)(0xD800 | c >> 10));
            units_add(text, (uint16_t)(0xDC00 | (c & 0x3FF)));
        } else
            units_add(text, (uint16_t)c);
    }
}

static THREAD_LOCAL Units input_line;
static Units *arguments_text;
static int64_t argument_count;

/* Reads a line (without its line break) into the runtime's buffer: its length in code units, or -1 at the end of input. */
LARVA_API int64_t larva_read_line(void) {
    fflush(stdout);
    input_line.length = 0;
#ifdef _WIN32
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
    DWORD mode;
    if (GetConsoleMode(in, &mode)) {
        /* A console gives UTF-16 itself. */
        int any = 0;
        int64_t result = -1;
        BLOCKING_ENTER();
        for (;;) {
            wchar_t unit;
            DWORD read = 0;
            if (!ReadConsoleW(in, &unit, 1, &read, NULL) || read == 0) {
                result = any ? input_line.length : -1;
                goto console_done;
            }
            any = 1;
            if (unit == L'\n')
                break;
            if (unit == 0x1A && input_line.length == 0)
                goto console_done; /* Ctrl+Z */
            units_add(&input_line, (uint16_t)unit);
        }
        if (input_line.length > 0 && input_line.units[input_line.length - 1] == '\r')
            input_line.length--;
        result = input_line.length;
    console_done:
        blocking_leave();
        return result;
    }
#endif
    static THREAD_LOCAL unsigned char *bytes;
    static THREAD_LOCAL size_t capacity;
    size_t count = 0;
    int c, any = 0;
    BLOCKING_ENTER();
    while ((c = getchar()) != EOF) {
        any = 1;
        if (c == '\n')
            break;
        if (count == capacity) {
            capacity = capacity ? capacity * 2 : 128;
            bytes = (unsigned char *)realloc(bytes, capacity);
            if (!bytes) {
                fputs("larva: out of memory\n", stderr);
                larva_exit(1);
            }
        }
        bytes[count++] = (unsigned char)c;
    }
    blocking_leave();
    if (!any)
        return -1;
    if (count > 0 && bytes[count - 1] == '\r')
        count--;
    units_utf8(&input_line, bytes, count);
    return input_line.length;
}

LARVA_API int64_t larva_read_unit(int64_t index) {
    return index >= 0 && index < input_line.length ? input_line.units[index] : 0;
}

/* A float as text (what larva_print_f64 prints), read back a unit at a time. */
static THREAD_LOCAL char formatted[64];
static THREAD_LOCAL int64_t formatted_length;

LARVA_API int64_t larva_format_f64(int64_t bits) {
    double value;
    memcpy(&value, &bits, sizeof value);
    if (value != value)
        strcpy(formatted, "nan");
    else if (value > 1.7976931348623157e308)
        strcpy(formatted, "inf");
    else if (value < -1.7976931348623157e308)
        strcpy(formatted, "-inf");
    else
        snprintf(formatted, sizeof formatted, "%.15g", value);
    formatted_length = (int64_t)strlen(formatted);
    return formatted_length;
}

LARVA_API int64_t larva_format_unit(int64_t index) {
    return index >= 0 && index < formatted_length ? (unsigned char)formatted[index] : 0;
}

LARVA_API int64_t larva_args_count(void) { return argument_count; }

LARVA_API int64_t larva_args_length(int64_t index) {
    return index >= 0 && index < argument_count ? arguments_text[index].length : 0;
}

LARVA_API int64_t larva_args_unit(int64_t index, int64_t at) {
    return index >= 0 && index < argument_count && at >= 0 && at < arguments_text[index].length ? arguments_text[index].units[at] : 0;
}

/* ── System.IO: files, folders, the environment, processes ──────── */

#ifndef _WIN32
#include <sys/stat.h>
#include <sys/wait.h>
#include <dirent.h>
#include <errno.h>
#include <unistd.h>
#endif

static THREAD_LOCAL unsigned char *file_buffer;
static THREAD_LOCAL int64_t file_size;
static THREAD_LOCAL Units *folder_entries;
static THREAD_LOCAL int64_t folder_count;
static THREAD_LOCAL Units environment_value;
static THREAD_LOCAL int environment_set;

#ifdef _WIN32
/* A str (its length, then UTF-16 units) as a NUL-terminated wide string: Windows paths are UTF-16. */
static wchar_t *io_text(const int64_t *text) {
    wchar_t *wide = (wchar_t *)malloc(((size_t)text[0] + 1) * sizeof(wchar_t));
    if (!wide)
        return NULL;
    memcpy(wide, text + 1, (size_t)text[0] * sizeof(wchar_t));
    wide[text[0]] = 0;
    return wide;
}
#else
/* A str as NUL-terminated UTF-8 (what POSIX paths and the environment use). */
static char *io_text(const int64_t *text) {
    const uint16_t *units = (const uint16_t *)(text + 1);
    char *bytes = (char *)malloc((size_t)text[0] * 3 + 1), *out = bytes;
    if (!bytes)
        return NULL;
    for (int64_t i = 0; i < text[0]; i++) {
        uint32_t c = units[i];
        if (c >= 0xD800 && c < 0xDC00 && i + 1 < text[0] && units[i + 1] >= 0xDC00 && units[i + 1] < 0xE000)
            c = 0x10000 + ((c - 0xD800) << 10) + (units[++i] - 0xDC00);
        if (c < 0x80) {
            *out++ = (char)c;
        } else if (c < 0x800) {
            *out++ = (char)(0xC0 | c >> 6);
            *out++ = (char)(0x80 | (c & 0x3F));
        } else if (c < 0x10000) {
            *out++ = (char)(0xE0 | c >> 12);
            *out++ = (char)(0x80 | (c >> 6 & 0x3F));
            *out++ = (char)(0x80 | (c & 0x3F));
        } else {
            *out++ = (char)(0xF0 | c >> 18);
            *out++ = (char)(0x80 | (c >> 12 & 0x3F));
            *out++ = (char)(0x80 | (c >> 6 & 0x3F));
            *out++ = (char)(0x80 | (c & 0x3F));
        }
    }
    *out = 0;
    return bytes;
}
#endif

/* Reads the whole file into the runtime's buffer: its size, or -1. */
#ifdef _WIN32
static int64_t file_read_blocking(const wchar_t *name) {
    FILE *file = _wfopen(name, L"rb");
#else
static int64_t file_read_blocking(const char *name) {
    FILE *file = fopen(name, "rb");
#endif
    if (!file)
        return -1;
    /* The size first, then one read into a buffer that large (it doubles if the file grows meanwhile). */
    size_t capacity = 65536;
#ifdef _WIN32
    if (_fseeki64(file, 0, SEEK_END) == 0) {
        int64_t end = _ftelli64(file);
        if (end > 0)
            capacity = (size_t)end + 1;
        _fseeki64(file, 0, SEEK_SET);
    }
#else
    if (fseeko(file, 0, SEEK_END) == 0) {
        off_t end = ftello(file);
        if (end > 0)
            capacity = (size_t)end + 1;
        fseeko(file, 0, SEEK_SET);
    }
#endif
    unsigned char *buffer = (unsigned char *)malloc(capacity);
    if (!buffer) {
        fclose(file);
        return -1;
    }
    size_t size = 0, read;
    while ((read = fread(buffer + size, 1, capacity - size, file)) > 0) {
        size += read;
        if (size == capacity) {
            unsigned char *grown = (unsigned char *)realloc(buffer, capacity * 2);
            if (!grown) {
                free(buffer);
                fclose(file);
                return -1;
            }
            buffer = grown;
            capacity *= 2;
        }
    }
    fclose(file);
    free(file_buffer);
    file_buffer = buffer;
    file_size = (int64_t)size;
    return file_size;
}

LARVA_API int64_t larva_file_read(const int64_t *path) {
    file_size = 0;
#ifdef _WIN32
    wchar_t *name = io_text(path);
#else
    char *name = io_text(path);
#endif
    if (!name)
        return -1;
    /* Opening and reading may wait (a slow disk, a network path): a collection goes on meanwhile. */
    BLOCKING_ENTER();
    int64_t result = file_read_blocking(name);
    blocking_leave();
    free(name);
    return result;
}

/* Copies the file read last into a u8[] (its length, then the bytes). */
LARVA_API void larva_file_take(int64_t *bytes) {
    int64_t count = bytes[0] < file_size ? bytes[0] : file_size;
    if (count > 0)
        memcpy(bytes + 1, file_buffer, (size_t)count);
}

/* Writes a u8[] as the file's content (or at its end): 0, or -1. */
LARVA_API int64_t larva_file_write(const int64_t *path, const int64_t *bytes, int64_t append) {
#ifdef _WIN32
    wchar_t *name = io_text(path);
    FILE *file = name ? _wfopen(name, append ? L"ab" : L"wb") : NULL;
#else
    char *name = io_text(path);
    FILE *file = name ? fopen(name, append ? "ab" : "wb") : NULL;
#endif
    free(name);
    if (!file)
        return -1;
    BLOCKING_ENTER();
    size_t written = bytes[0] > 0 ? fwrite(bytes + 1, 1, (size_t)bytes[0], file) : 0;
    int closed = fclose(file);
    blocking_leave();
    return written == (size_t)bytes[0] && closed == 0 ? 0 : -1;
}

/* 0: nothing there, 1: a file, 2: a folder. */
LARVA_API int64_t larva_file_kind(const int64_t *path) {
#ifdef _WIN32
    wchar_t *name = io_text(path);
    DWORD attributes = name ? GetFileAttributesW(name) : INVALID_FILE_ATTRIBUTES;
    free(name);
    if (attributes == INVALID_FILE_ATTRIBUTES)
        return 0;
    return attributes & FILE_ATTRIBUTE_DIRECTORY ? 2 : 1;
#else
    char *name = io_text(path);
    struct stat info;
    int found = name && stat(name, &info) == 0;
    free(name);
    return !found ? 0 : S_ISDIR(info.st_mode) ? 2 : 1;
#endif
}

/* Deletes a file, or an empty folder: 0, or -1. */
LARVA_API int64_t larva_file_delete(const int64_t *path) {
#ifdef _WIN32
    wchar_t *name = io_text(path);
    if (!name)
        return -1;
    DWORD attributes = GetFileAttributesW(name);
    BOOL done = attributes != INVALID_FILE_ATTRIBUTES
        && (attributes & FILE_ATTRIBUTE_DIRECTORY ? RemoveDirectoryW(name) : DeleteFileW(name));
    free(name);
    return done ? 0 : -1;
#else
    char *name = io_text(path);
    int failed = !name || remove(name) != 0;
    free(name);
    return failed ? -1 : 0;
#endif
}

/* When it was last written: milliseconds since 1970-01-01 UTC, or -1. */
LARVA_API int64_t larva_file_time(const int64_t *path) {
#ifdef _WIN32
    wchar_t *name = io_text(path);
    WIN32_FILE_ATTRIBUTE_DATA data;
    BOOL found = name && GetFileAttributesExW(name, GetFileExInfoStandard, &data);
    free(name);
    if (!found)
        return -1;
    int64_t ticks = (int64_t)(((uint64_t)data.ftLastWriteTime.dwHighDateTime << 32) | data.ftLastWriteTime.dwLowDateTime);
    return (ticks - 116444736000000000LL) / 10000;
#else
    char *name = io_text(path);
    struct stat info;
    int found = name && stat(name, &info) == 0;
    free(name);
    return found ? (int64_t)info.st_mtime * 1000 : -1;
#endif
}

/* Makes a folder and the missing folders above it: 0 when it exists after, -1 otherwise. */
LARVA_API int64_t larva_dir_create(const int64_t *path) {
#ifdef _WIN32
    wchar_t *name = io_text(path);
    if (!name)
        return -1;
    for (wchar_t *at = name + 1; *at; at++) {
        if ((*at == L'\\' || *at == L'/') && at[-1] != L':') {
            wchar_t kept = *at;
            *at = 0;
            CreateDirectoryW(name, NULL);
            *at = kept;
        }
    }
    CreateDirectoryW(name, NULL);
    DWORD attributes = GetFileAttributesW(name);
    free(name);
    return attributes != INVALID_FILE_ATTRIBUTES && attributes & FILE_ATTRIBUTE_DIRECTORY ? 0 : -1;
#else
    char *name = io_text(path);
    if (!name)
        return -1;
    for (char *at = name + 1; *at; at++) {
        if (*at == '/') {
            *at = 0;
            mkdir(name, 0777);
            *at = '/';
        }
    }
    mkdir(name, 0777);
    struct stat info;
    int made = stat(name, &info) == 0 && S_ISDIR(info.st_mode);
    free(name);
    return made ? 0 : -1;
#endif
}

static int compare_entries(const void *a, const void *b) {
    const Units *x = (const Units *)a, *y = (const Units *)b;
    int64_t shorter = x->length < y->length ? x->length : y->length;
    for (int64_t i = 0; i < shorter; i++) {
        if (x->units[i] != y->units[i])
            return x->units[i] < y->units[i] ? -1 : 1;
    }
    return x->length < y->length ? -1 : x->length > y->length ? 1 : 0;
}

static Units *next_entry(void) {
    static THREAD_LOCAL int64_t capacity;  /* with folder_entries: each thread lists on its own */
    if (folder_count == capacity) {
        capacity = capacity ? capacity * 2 : 32;
        folder_entries = (Units *)realloc(folder_entries, (size_t)capacity * sizeof(Units));
        if (!folder_entries) {
            fputs("larva: out of memory\n", stderr);
            larva_exit(1);
        }
    }
    Units *entry = &folder_entries[folder_count++];
    entry->units = NULL;
    entry->length = entry->capacity = 0;
    return entry;
}

/* Lists a folder's entries (names, sorted) into the runtime: how many, or -1. */
LARVA_API int64_t larva_dir_list(const int64_t *path) {
    for (int64_t i = 0; i < folder_count; i++)
        free(folder_entries[i].units);
    folder_count = 0;
#ifdef _WIN32
    wchar_t *name = io_text(path);
    if (!name)
        return -1;
    size_t length = wcslen(name);
    wchar_t *pattern = (wchar_t *)malloc((length + 3) * sizeof(wchar_t));
    memcpy(pattern, name, length * sizeof(wchar_t));
    wcscpy(pattern + length, length && (name[length - 1] == L'\\' || name[length - 1] == L'/') ? L"*" : L"\\*");
    free(name);
    WIN32_FIND_DATAW found;
    HANDLE search = FindFirstFileW(pattern, &found);
    free(pattern);
    if (search == INVALID_HANDLE_VALUE)
        return -1;
    do {
        if (wcscmp(found.cFileName, L".") == 0 || wcscmp(found.cFileName, L"..") == 0)
            continue;
        Units *entry = next_entry();
        for (wchar_t *c = found.cFileName; *c; c++)
            units_add(entry, (uint16_t)*c);
    } while (FindNextFileW(search, &found));
    FindClose(search);
#else
    char *name = io_text(path);
    DIR *folder = name ? opendir(name) : NULL;
    free(name);
    if (!folder)
        return -1;
    struct dirent *found;
    while ((found = readdir(folder)) != NULL) {
        if (strcmp(found->d_name, ".") == 0 || strcmp(found->d_name, "..") == 0)
            continue;
        units_utf8(next_entry(), (const unsigned char *)found->d_name, strlen(found->d_name));
    }
    closedir(folder);
#endif
    qsort(folder_entries, (size_t)folder_count, sizeof(Units), compare_entries);
    return folder_count;
}

LARVA_API int64_t larva_dir_length(int64_t index) {
    return index >= 0 && index < folder_count ? folder_entries[index].length : 0;
}

LARVA_API int64_t larva_dir_unit(int64_t index, int64_t at) {
    return index >= 0 && index < folder_count && at >= 0 && at < folder_entries[index].length ? folder_entries[index].units[at] : 0;
}

/* An environment variable into the runtime: its length in code units, or -1 when it is not set. */
LARVA_API int64_t larva_env_get(const int64_t *variable) {
    environment_value.length = 0;
    environment_set = 0;
#ifdef _WIN32
    wchar_t *name = io_text(variable);
    DWORD size = name ? GetEnvironmentVariableW(name, NULL, 0) : 0;
    if (size > 0) {
        wchar_t *value = (wchar_t *)malloc(size * sizeof(wchar_t));
        DWORD length = value ? GetEnvironmentVariableW(name, value, size) : 0;
        for (DWORD i = 0; i < length; i++)
            units_add(&environment_value, (uint16_t)value[i]);
        free(value);
        environment_set = 1;
    }
    free(name);
#else
    char *name = io_text(variable);
    const char *value = name ? getenv(name) : NULL;
    if (value) {
        units_utf8(&environment_value, (const unsigned char *)value, strlen(value));
        environment_set = 1;
    }
    free(name);
#endif
    return environment_set ? environment_value.length : -1;
}

LARVA_API int64_t larva_env_unit(int64_t index) {
    return index >= 0 && index < environment_value.length ? environment_value.units[index] : 0;
}

#ifndef _WIN32
#include <fcntl.h>
#ifdef __linux__
#include <sys/syscall.h>
#endif
#ifdef __APPLE__
#include <mach-o/dyld.h>
#endif

/* Copies a file's bytes and permissions into a new one beside `to`, then puts it there: a reader never sees half of it. */
static int64_t copy_file(const char *from, const char *to, int replace) {
    struct stat info;
    int in = open(from, O_RDONLY | O_NONBLOCK | O_CLOEXEC); /* a pipe with nobody at its other end is not waited for */
    if (in < 0)
        return -1;
    char *made = (char *)malloc(strlen(to) + 16);
    if (!made || fstat(in, &info) != 0 || !S_ISREG(info.st_mode)) {
        free(made);
        close(in);
        return -1;
    }
    sprintf(made, "%s.XXXXXX", to);
    int out = mkstemp(made), failed = out < 0;
    char block[65536];
    while (!failed) {
        ssize_t got = read(in, block, sizeof block);
        if (got < 0 && errno == EINTR)
            continue;
        if (got <= 0) {
            failed = got < 0;
            break;
        }
        for (ssize_t done = 0; done < got && !failed;) {
            ssize_t put = write(out, block + done, (size_t)(got - done));
            if (put < 0 && errno != EINTR)
                failed = 1;
            else if (put > 0)
                done += put;
        }
    }
    close(in);
    if (out >= 0) {
        failed |= fchmod(out, info.st_mode & 07777) != 0;
        failed |= close(out) != 0;
        if (!failed)
            failed = replace ? rename(made, to) != 0 : link(made, to) != 0;
        if (failed || !replace)
            unlink(made);
    }
    free(made);
    return failed ? -1 : 0;
}

/* Moves a file or a folder where there is nothing: -1 when there is something. */
static int64_t move_to_nothing(const char *from, const char *to) {
#if defined(__linux__) && defined(SYS_renameat2)
    if (syscall(SYS_renameat2, AT_FDCWD, from, AT_FDCWD, to, 1u) == 0) /* 1: RENAME_NOREPLACE */
        return 0;
    if (errno != ENOSYS && errno != EINVAL)
        return -1;
#elif defined(__APPLE__) && defined(RENAME_EXCL)
    if (renamex_np(from, to, RENAME_EXCL) == 0)
        return 0;
    if (errno != ENOTSUP && errno != EINVAL)
        return -1;
#endif
    /* A file system without it: a second name is made only where there is none. A folder has no second name: it is looked at first. */
    struct stat info;
    if (lstat(from, &info) != 0)
        return -1;
    if (!S_ISDIR(info.st_mode) && link(from, to) == 0)
        return unlink(from) == 0 ? 0 : -1;
    if (!S_ISDIR(info.st_mode) && errno == EEXIST)
        return -1;
    return lstat(to, &info) == 0 || rename(from, to) != 0 ? -1 : 0;
}
#endif

#ifdef _WIN32
/* Puts `from` in the place of `to` while others read `to`, as POSIX does: who has it open keeps reading the old one. */
static int64_t replace_open_file(const wchar_t *from, const wchar_t *to) {
    typedef struct {
        DWORD flags;
        HANDLE root;
        DWORD bytes;
        wchar_t name[1];
    } Rename;
    DWORD length = GetFullPathNameW(to, 0, NULL, NULL);
    Rename *rename = length ? (Rename *)calloc(1, sizeof(Rename) + length * sizeof(wchar_t)) : NULL;
    if (!rename)
        return -1;
    length = GetFullPathNameW(to, length, rename->name, NULL);
    rename->flags = 1 | 2; /* FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS */
    rename->bytes = length * sizeof(wchar_t);
    HANDLE file = CreateFileW(from, DELETE | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    int64_t result = -1;
    if (file != INVALID_HANDLE_VALUE) {
        if (SetFileInformationByHandle(file, (FILE_INFO_BY_HANDLE_CLASS)22, rename, (DWORD)(sizeof(Rename) + length * sizeof(wchar_t))))
            result = 0; /* 22: FileRenameInfoEx */
        CloseHandle(file);
    }
    free(rename);
    return result;
}
#endif

/* file.more: see Intrinsics.cs for what each number does. */
LARVA_API int64_t larva_file_more(int64_t what, const int64_t *path, const int64_t *other) {
    int64_t result = -1;
    if (what >= 8) {
        environment_value.length = 0;
        environment_set = 0;
    }
#ifdef _WIN32
    wchar_t *from = io_text(path), *to = io_text(other);
    if (from && to) {
        DWORD attributes = what == 5 || what == 6 ? GetFileAttributesW(from) : 0;
        if (what == 1 || what == 2) {
            BLOCKING_ENTER();  /* to another drive it is a copy */
            result = MoveFileExW(from, to, MOVEFILE_COPY_ALLOWED | MOVEFILE_WRITE_THROUGH | (what == 2 ? MOVEFILE_REPLACE_EXISTING : 0)) ? 0 : -1;
            if (result != 0 && what == 2 && (GetLastError() == ERROR_ACCESS_DENIED || GetLastError() == ERROR_SHARING_VIOLATION))
                result = replace_open_file(from, to);
            blocking_leave();
        } else if (what == 3 || what == 4) {
            BLOCKING_ENTER();  /* as long as the file takes */
            result = CopyFileW(from, to, what == 3) ? 0 : -1;
            blocking_leave();
        } else if (what == 5) {
            result = attributes == INVALID_FILE_ATTRIBUTES ? -1 : attributes & FILE_ATTRIBUTE_REPARSE_POINT ? 1 : 0;
        } else if (what == 6) {
            WIN32_FILE_ATTRIBUTE_DATA data;
            if (attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY) && GetFileAttributesExW(from, GetFileExInfoStandard, &data))
                result = (int64_t)(((uint64_t)data.nFileSizeHigh << 32) | data.nFileSizeLow);
        } else if (what == 7) {
            result = SetCurrentDirectoryW(from) ? 0 : -1;
        } else if (what >= 8 && what <= 10) {
            DWORD capacity = 32768;
            wchar_t *text = (wchar_t *)malloc(capacity * sizeof(wchar_t));
            DWORD length = !text ? 0 : what == 8 ? GetFullPathNameW(from, capacity, text, NULL)
                : what == 9 ? GetCurrentDirectoryW(capacity, text) : GetModuleFileNameW(NULL, text, capacity);
            if (length > 0 && length < capacity) {
                for (DWORD i = 0; i < length; i++)
                    units_add(&environment_value, (uint16_t)text[i]);
                environment_set = 1;
                result = environment_value.length;
            }
            free(text);
        } else if (what == 11) {
            HANDLE file = CreateFileW(from, FILE_WRITE_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
            if (file != INVALID_HANDLE_VALUE) {
                int64_t time = 0;
                for (const wchar_t *digit = to + (*to == L'-'); *digit; digit++)
                    time = time * 10 + (*digit - L'0');
                uint64_t ticks = (uint64_t)((*to == L'-' ? -time : time) * 10000 + 116444736000000000LL);
                FILETIME when = { (DWORD)ticks, (DWORD)(ticks >> 32) };
                result = SetFileTime(file, NULL, NULL, &when) ? 0 : -1;
                CloseHandle(file);
            }
        } else if (what == 12) {
            /* The temporary folder is the user's own. */
            HANDLE file = CreateFileW(from, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
            if (file != INVALID_HANDLE_VALUE) {
                CloseHandle(file);
                result = 0;
            }
        } else if (what == 13) {
            result = CreateDirectoryW(from, NULL) ? 0 : -1;
        }
    }
#else
    char *from = io_text(path), *to = io_text(other);
    if (from && to) {
        struct stat info;
        if (what == 1) {
            result = move_to_nothing(from, to);
        } else if (what == 2) {
            result = rename(from, to) == 0 ? 0 : -1;
        } else if (what == 3 || what == 4) {
            BLOCKING_ENTER();  /* as long as the file takes */
            result = copy_file(from, to, what == 4);
            blocking_leave();
        } else if (what == 5) {
            result = lstat(from, &info) != 0 ? -1 : S_ISLNK(info.st_mode) ? 1 : 0;
        } else if (what == 6) {
            result = stat(from, &info) != 0 || !S_ISREG(info.st_mode) ? -1 : (int64_t)info.st_size;
        } else if (what == 7) {
            result = chdir(from) == 0 ? 0 : -1;
        } else if (what == 11) {
            int64_t when = strtoll(to, NULL, 10);
            struct timespec times[2];
            times[0].tv_sec = 0;
            times[0].tv_nsec = UTIME_OMIT;  /* the last access stays */
            times[1].tv_sec = (time_t)(when / 1000 - (when % 1000 < 0));
            times[1].tv_nsec = (long)((when % 1000 + 1000) % 1000) * 1000000;
            result = utimensat(AT_FDCWD, from, times, 0) == 0 ? 0 : -1;
        } else if (what == 12) {
            int file = open(from, O_CREAT | O_EXCL | O_WRONLY | O_CLOEXEC, 0600);
            if (file >= 0) {
                close(file);
                result = 0;
            }
        } else if (what == 13) {
            result = mkdir(from, 0700) == 0 ? 0 : -1;
        } else if (what >= 8 && what <= 10) {
            char text[16384];
            text[0] = 0;
            if (what == 10) {
#ifdef __APPLE__
                uint32_t size = sizeof text;
                if (_NSGetExecutablePath(text, &size) != 0)
                    text[0] = 0;
#else
                ssize_t length = readlink("/proc/self/exe", text, sizeof text - 1);
                text[length > 0 ? length : 0] = 0;
#endif
            } else if ((what == 9 || from[0] != '/') && !getcwd(text, sizeof text)) {
                text[0] = 0;
            }
            size_t length = strlen(text);
            if (what == 8) {
                /* Folder by folder: `.` and an empty one are dropped, `..` takes the last one out. Links stay as they are. */
                const char *at = from;
                int absolute = from[0] == '/' || length > 0;
                while (*at) {
                    while (*at == '/')
                        at++;
                    size_t part = strcspn(at, "/");
                    if (part == 2 && at[0] == '.' && at[1] == '.') {
                        while (length > 0 && text[--length] != '/') { }
                    } else if (part > 0 && !(part == 1 && at[0] == '.')) {
                        if (length + part + 2 > sizeof text) {
                            absolute = 0;
                            break;
                        }
                        if (length == 0 || text[length - 1] != '/')
                            text[length++] = '/';
                        memcpy(text + length, at, part);
                        length += part;
                    }
                    at += part;
                }
                if (absolute && length == 0)
                    text[length++] = '/';
                if (!absolute)
                    length = 0;
            }
            if (length > 0) {
                units_utf8(&environment_value, (const unsigned char *)text, length);
                environment_set = 1;
                result = environment_value.length;
            }
        }
    }
#endif
    free(from);
    free(to);
    return result;
}

/* Text (ASCII digits, sign, point, exponent: the library checks it) to a float, correctly rounded: its bits. */
LARVA_API int64_t larva_parse_f64(const int64_t *text) {
    char digits[512];
    int64_t length = text[0] < 511 ? text[0] : 511;
    const uint16_t *units = (const uint16_t *)(text + 1);
    for (int64_t i = 0; i < length; i++)
        digits[i] = units[i] < 128 ? (char)units[i] : '?';
    digits[length] = 0;
    char *end;
    double value = strtod(digits, &end);
    if (end == digits || *end != 0) {
        uint64_t nan = 0x7FF8000000000000ULL;
        memcpy(&value, &nan, sizeof value);
    }
    int64_t bits;
    memcpy(&bits, &value, sizeof bits);
    return bits;
}

#pragma optimize("", on)
/* ── Streams (System.IO) ───────────────────────────────────────────── */

/* Open files by handle: 0, 1 and 2 are standard input, output and error. A slot is NULL once closed. */
typedef struct {
    FILE *file;
    /* What was done last: 1 read, 2 wrote, 0 neither yet (or it seeked since). C asks for a seek between a read and a
       write; one only then keeps the file's buffer for reads and writes that go on in the same direction. */
    uint8_t last;
} RtStream;

/* ── TCP (System.Net) ───────────────────────────────────────────────
 * Sockets share the stream handles: a socket handle has SOCKET_TAG set and indexes `sock_table`; stream.read/write/close
 * see the tag and use the socket calls. */
#define SOCKET_TAG ((int64_t)1 << 40)
#ifdef _WIN32
typedef SOCKET rt_socket;
#define RT_BAD_SOCKET INVALID_SOCKET
#define rt_closesocket closesocket
#else
#include <sys/socket.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <arpa/inet.h>
#include <netdb.h>
#include <unistd.h>
#include <sys/wait.h>
#include <sys/resource.h>
#include <signal.h>
#include <poll.h>
#ifdef __linux__
#include <sys/epoll.h>
#else
#include <sys/event.h>
#endif
#include <fcntl.h>
typedef int rt_socket;
#define RT_BAD_SOCKET (-1)
#define rt_closesocket close
#endif
/* The tables of socket and process handles grow in chunks that never move, so a thread reads its entry without a lock
 * while another adds one; adding and closing take `handle_lock`. A closed handle's slot is given to the next one made. */
#define IO_CHUNK 1024
#define IO_CHUNKS 4096
#ifdef _WIN32
static SRWLOCK handle_lock = SRWLOCK_INIT;
#define HANDLE_LOCK() AcquireSRWLockExclusive(&handle_lock)
#define HANDLE_UNLOCK() ReleaseSRWLockExclusive(&handle_lock)
#else
static pthread_mutex_t handle_lock = PTHREAD_MUTEX_INITIALIZER;
#define HANDLE_LOCK() pthread_mutex_lock(&handle_lock)
#define HANDLE_UNLOCK() pthread_mutex_unlock(&handle_lock)
#endif

#ifdef MSG_NOSIGNAL
#define RT_SEND_FLAGS MSG_NOSIGNAL /* a closed connection is an error, not SIGPIPE */
#else
#define RT_SEND_FLAGS 0
#endif
static rt_socket *sock_chunks[IO_CHUNKS];
static volatile int64_t sock_count;
static int64_t *sock_free;
static int64_t sock_free_count, sock_free_capacity;
static int net_ready;

static void net_init(void) {
#ifdef _WIN32
    if (!net_ready) {
        WSADATA data;
        WSAStartup(MAKEWORD(2, 2), &data);
        net_ready = 1;
    }
#else
    net_ready = 1;
#endif
}

/* Small text helpers of their own (Windows programs link no C library). */
static const char *rt_find_char(const char *text, char c) {
    for (; *text; text++)
        if (*text == c) return text;
    return NULL;
}

/* A free slot's index pushed for reuse (under the lock). */
static void free_push(int64_t **list, int64_t *count, int64_t *capacity, int64_t index) {
    if (*count >= *capacity) {
        int64_t grown_capacity = *capacity ? *capacity * 2 : 64;
        int64_t *grown = (int64_t *)realloc(*list, (size_t)grown_capacity * sizeof(int64_t));
        if (!grown)
            return; /* the slot is not reused */
        *list = grown;
        *capacity = grown_capacity;
    }
    (*list)[(*count)++] = index;
}

/* What net.poll was asked to tell about a socket (net.watch), under HANDLE_LOCK: bit 1 to read, 2 to write; on Windows also
   the request the system has for each, and what this end shut down: the system does not tell about that. */
typedef struct {
    int armed, over;
    void *asked[2];
} rt_watch;
static rt_watch *watch_chunks[IO_CHUNKS];

static int64_t sock_add(rt_socket s) {
    HANDLE_LOCK();
    int64_t index;
    if (sock_free_count > 0)
        index = sock_free[--sock_free_count];
    else {
        index = sock_count;
        int64_t chunk = index / IO_CHUNK;
        if (chunk >= IO_CHUNKS) {
            HANDLE_UNLOCK();
            rt_closesocket(s);
            return -1;
        }
        if (!sock_chunks[chunk]) {
            rt_socket *made = (rt_socket *)malloc(IO_CHUNK * sizeof(rt_socket));
            if (!made) {
                HANDLE_UNLOCK();
                rt_closesocket(s);
                return -1;
            }
            for (int i = 0; i < IO_CHUNK; i++)
                made[i] = RT_BAD_SOCKET;
            watch_chunks[chunk] = (rt_watch *)calloc(IO_CHUNK, sizeof(rt_watch));
            if (!watch_chunks[chunk]) {
                free(made);
                HANDLE_UNLOCK();
                rt_closesocket(s);
                return -1;
            }
            sock_chunks[chunk] = made;
        }
    }
    sock_chunks[index / IO_CHUNK][index % IO_CHUNK] = s;
    if (index == sock_count)
        sock_count = index + 1;
    HANDLE_UNLOCK();
    return SOCKET_TAG | index;
}

static rt_socket sock_of(int64_t handle) {
    if (!(handle & SOCKET_TAG))
        return RT_BAD_SOCKET;
    int64_t i = handle & ~SOCKET_TAG;
    return i >= 0 && i < sock_count ? sock_chunks[i / IO_CHUNK][i % IO_CHUNK] : RT_BAD_SOCKET;
}

/* Closes a socket handle: 0, or -1. */
static int64_t sock_close(int64_t handle) {
    HANDLE_LOCK();
    rt_socket s = sock_of(handle);
    if (s == RT_BAD_SOCKET) {
        HANDLE_UNLOCK();
        return -1;
    }
    int64_t i = handle & ~SOCKET_TAG;
    sock_chunks[i / IO_CHUNK][i % IO_CHUNK] = RT_BAD_SOCKET;
    memset(&watch_chunks[i / IO_CHUNK][i % IO_CHUNK], 0, sizeof(rt_watch));
    free_push(&sock_free, &sock_free_count, &sock_free_capacity, i);
    HANDLE_UNLOCK();
#ifndef _WIN32
    shutdown(s, SHUT_RDWR); /* wakes an accept or a read waiting on it in another thread (close alone does not) */
#endif
    return rt_closesocket(s) == 0 ? 0 : -1;
}

/* Decimal digits of `value` into `text` (at least 12 wide), as wide or narrow characters. */
static void port_text(int64_t value, char *text) {
    char digits[24];
    int n = 0;
    if (value <= 0) { text[0] = '0'; text[1] = 0; return; }
    while (value > 0 && n < 23) { digits[n++] = (char)('0' + value % 10); value /= 10; }
    for (int i = 0; i < n; i++) text[i] = digits[n - 1 - i];
    text[n] = 0;
}

/* A connection made or accepted: no delay for small writes, and (POSIX) no SIGPIPE when the other end is gone. */
static void sock_ready(rt_socket s) {
    int one = 1;
    setsockopt(s, IPPROTO_TCP, TCP_NODELAY, (const char *)&one, sizeof one);
#ifdef SO_NOSIGPIPE
    setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, (const char *)&one, sizeof one);
#endif
}

LARVA_API int64_t larva_net_connect(const int64_t *host, int64_t port) {
    net_init();
    char service[24];
    port_text(port, service);
    rt_socket s = RT_BAD_SOCKET;
#ifdef _WIN32
    wchar_t *name = io_text(host);
    if (!name)
        return -1;
    wchar_t wservice[24];
    for (int i = 0; i < 24; i++) { wservice[i] = (wchar_t)service[i]; if (!service[i]) break; }
    ADDRINFOW hints, *found = NULL;
    memset(&hints, 0, sizeof hints);
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    hints.ai_protocol = IPPROTO_TCP;
    BLOCKING_ENTER();  /* resolving the name waits on the network too */
    int unresolved = GetAddrInfoW(name, wservice, &hints, &found) != 0;
    blocking_leave();
    if (unresolved) { free(name); return -1; }
    BLOCKING_ENTER();
    for (ADDRINFOW *a = found; a; a = a->ai_next) {
        s = socket(a->ai_family, a->ai_socktype, a->ai_protocol);
        if (s == RT_BAD_SOCKET) continue;
        if (connect(s, a->ai_addr, (int)a->ai_addrlen) == 0) break;
        rt_closesocket(s);
        s = RT_BAD_SOCKET;
    }
    blocking_leave();
    FreeAddrInfoW(found);
    free(name);
#else
    char *name = io_text(host);
    if (!name)
        return -1;
    struct addrinfo hints, *found = NULL;
    memset(&hints, 0, sizeof hints);
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    hints.ai_protocol = IPPROTO_TCP;
    BLOCKING_ENTER();  /* resolving the name waits on the network too */
    int unresolved = getaddrinfo(name, service, &hints, &found) != 0;
    blocking_leave();
    if (unresolved) { free(name); return -1; }
    BLOCKING_ENTER();
    for (struct addrinfo *a = found; a; a = a->ai_next) {
        s = socket(a->ai_family, a->ai_socktype, a->ai_protocol);
        if (s == RT_BAD_SOCKET) continue;
        if (connect(s, a->ai_addr, a->ai_addrlen) == 0) break;
        rt_closesocket(s);
        s = RT_BAD_SOCKET;
    }
    blocking_leave();
    freeaddrinfo(found);
    free(name);
#endif
    if (s == RT_BAD_SOCKET)
        return -1;
    sock_ready(s);
    return sock_add(s);
}

/* A listener on `host` (a numeric address: "" or "0.0.0.0" every IPv4 address, "::" every address, IPv4 and IPv6,
   "127.0.0.1" or "::1" this machine only) at `port` (0: one the system picks): its handle, or -1. */
static int64_t net_listen_at(const char *host, int64_t port) {
    if (port > 65535)
        return -1;
    net_init();
    int six = host[0] && rt_find_char(host, ':') != NULL;
    rt_socket s = socket(six ? AF_INET6 : AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == RT_BAD_SOCKET)
        return -1;
    int one = 1, zero = 0;
#ifdef _WIN32
    setsockopt(s, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, (const char *)&one, sizeof one);
#else
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
#endif
    int bound;
    if (six) {
        setsockopt(s, IPPROTO_IPV6, IPV6_V6ONLY, (const char *)&zero, sizeof zero);
        struct sockaddr_in6 address;
        memset(&address, 0, sizeof address);
        address.sin6_family = AF_INET6;
        address.sin6_port = htons((unsigned short)(port < 0 ? 0 : port));
        if (inet_pton(AF_INET6, host, &address.sin6_addr) != 1) {
            rt_closesocket(s);
            return -1;
        }
        bound = bind(s, (struct sockaddr *)&address, sizeof address);
    } else {
        struct sockaddr_in address;
        memset(&address, 0, sizeof address);
        address.sin_family = AF_INET;
        address.sin_port = htons((unsigned short)(port < 0 ? 0 : port));
        if (!host[0])
            address.sin_addr.s_addr = htonl(INADDR_ANY);
        else if (inet_pton(AF_INET, host, &address.sin_addr) != 1) {
            rt_closesocket(s);
            return -1;
        }
        bound = bind(s, (struct sockaddr *)&address, sizeof address);
    }
    if (bound != 0 || listen(s, 128) != 0) {
        rt_closesocket(s);
        return -1;
    }
    return sock_add(s);
}

LARVA_API int64_t larva_net_listen(int64_t port) {
    return net_listen_at("", port);
}

LARVA_API int64_t larva_net_listen_at(const int64_t *host, int64_t port) {
    char address[64];
    const uint16_t *units = (const uint16_t *)(host + 1);
    int64_t length = host[0] < 63 ? host[0] : 63;
    for (int64_t i = 0; i < length; i++) {
        if (units[i] == 0 || units[i] >= 128)
            return -1; /* no address: cut short at a 0 it would be another, or every one */
        address[i] = (char)units[i];
    }
    if (host[0] != length)
        return -1;
    address[length] = 0;
    return net_listen_at(address, port);
}

/* Whether the last call on a socket failed only because it would have to wait. */
static int sock_would_wait(void) {
#ifdef _WIN32
    return WSAGetLastError() == WSAEWOULDBLOCK;
#else
    return errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR;
#endif
}

static void sock_waits(rt_socket s, int waits) {
#ifdef _WIN32
    u_long mode = waits ? 0 : 1;
    ioctlsocket(s, FIONBIO, &mode);
#else
    int flags = fcntl(s, F_GETFL, 0);
    if (flags >= 0)
        fcntl(s, F_SETFL, waits ? flags & ~O_NONBLOCK : flags | O_NONBLOCK);
#endif
}

/* Waits (the thread already marked as blocked) until `s` can be read (or accepts), or written: whether it can in `ms`
   (< 0: as long as it takes). */
static int sock_wait(rt_socket s, int writes, int ms) {
#ifdef _WIN32
    WSAPOLLFD one = { s, (SHORT)(writes ? POLLWRNORM : POLLRDNORM), 0 };
    return WSAPoll(&one, 1, ms) > 0;
#else
    struct pollfd one = { s, (short)(writes ? POLLOUT : POLLIN), 0 };
    int got;
    do got = poll(&one, 1, ms); while (got < 0 && errno == EINTR);
    return got > 0;
#endif
}

LARVA_API int64_t larva_net_accept(int64_t listener) {
    rt_socket s = sock_of(listener);
    if (s == RT_BAD_SOCKET)
        return -1;
    rt_socket c;
    BLOCKING_ENTER();
    /* A listener used without waiting (net.try) gives "it would wait": then the wait is here. */
    while ((c = accept(s, NULL, NULL)) == RT_BAD_SOCKET && sock_would_wait() && sock_of(listener) == s)
        sock_wait(s, 0, 1000);
    blocking_leave();
    if (c == RT_BAD_SOCKET)
        return -1;
    sock_waits(c, 1); /* it may take the listener's way */
    sock_ready(c);
    return sock_add(c);
}

/* After a read or a write that failed: whether it was only a connection used without waiting (net.try) that
   can go on now, after a wait as long as its timeout allows. */
static int sock_wait_again(rt_socket s, int writes) {
#ifdef _WIN32
    if (WSAGetLastError() != WSAEWOULDBLOCK)
        return 0;
    DWORD ms = 0;
    int size = sizeof ms;
    getsockopt(s, SOL_SOCKET, writes ? SO_SNDTIMEO : SO_RCVTIMEO, (char *)&ms, &size);
    return sock_wait(s, writes, ms == 0 ? -1 : (int)ms);
#else
    if (errno == EINTR)
        return 1;
    if ((errno != EAGAIN && errno != EWOULDBLOCK) || !(fcntl(s, F_GETFL, 0) & O_NONBLOCK))
        return 0; /* one that waits: its time limit is over */
    struct timeval limit = { 0, 0 };
    socklen_t size = sizeof limit;
    getsockopt(s, SOL_SOCKET, writes ? SO_SNDTIMEO : SO_RCVTIMEO, &limit, &size);
    int64_t ms = (int64_t)limit.tv_sec * 1000 + (limit.tv_usec + 999) / 1000;
    return sock_wait(s, writes, ms == 0 ? -1 : ms > 0x7FFFFFFF ? 0x7FFFFFFF : (int)ms);
#endif
}

/* net.try: reads (0), writes (1) or accepts (2) what can be at once: how many bytes, or the connection's handle; -1 when it
   fails, -2 when it would have to wait. */
LARVA_API int64_t larva_net_try(int64_t handle, int64_t what, int64_t *bytes, int64_t offset, int64_t count) {
    rt_socket s = sock_of(handle);
    if (s == RT_BAD_SOCKET || offset < 0 || count < 0 || offset > bytes[0] || count > bytes[0] - offset)
        return -1;
    if (what == 2) {
        sock_waits(s, 0);
        rt_socket c = accept(s, NULL, NULL);
        if (c == RT_BAD_SOCKET)
            return sock_would_wait() ? -2 : -1;
        sock_waits(c, 1);
        sock_ready(c);
        return sock_add(c);
    }
    if (count == 0)
        return 0;
    int size = (int)(count > 0x7FFFFFFF ? 0x7FFFFFFF : count);
    char *at = (char *)(bytes + 1) + offset;
#ifdef _WIN32
    sock_waits(s, 0); /* the calls that wait (stream.read and stream.write) then wait themselves */
    int flags = 0;
#else
    int flags = MSG_DONTWAIT;
#ifndef __linux__
    if (what == 1)
        sock_waits(s, 0); /* macOS takes no notice of MSG_DONTWAIT in a send */
#endif
#endif
    int64_t done = what == 0 ? recv(s, at, size, flags) : send(s, at, size, flags | RT_SEND_FLAGS);
    return done >= 0 ? done : sock_would_wait() ? -2 : -1;
}

/* ── Waiting for many connections at once ──────────────────────────
 * net.watch asks the system to tell once about a socket, net.poll waits for what it tells: the cost is that of the sockets
 * that can go on, not of the ones that wait. epoll on Linux, kqueue on macOS; on Windows a completion port with the
 * request WSAPoll itself makes (IOCTL_AFD_POLL), one for each thing watched. Closing a socket takes its watches away. */
#ifdef _WIN32
typedef struct {
    LARGE_INTEGER timeout;
    ULONG count, exclusive;
    struct { HANDLE handle; ULONG events; LONG status; } one;
} rt_afd_poll;
typedef struct {
    struct { union { LONG status; void *pointer; } u; ULONG_PTR information; } io; /* IO_STATUS_BLOCK */
    rt_afd_poll info;
    int64_t token;
} rt_asked;
typedef LONG (NTAPI *rt_device_control)(HANDLE, HANDLE, void *, void *, void *, ULONG, void *, ULONG, void *, ULONG);
typedef struct { USHORT length, maximum; wchar_t *text; } rt_nt_name;
typedef struct { ULONG length; HANDLE root; rt_nt_name *name; ULONG attributes; void *security, *quality; } rt_nt_attributes;
typedef LONG (NTAPI *rt_create_file)(HANDLE *, ULONG, rt_nt_attributes *, void *, LARGE_INTEGER *, ULONG, ULONG, ULONG, ULONG, void *, ULONG);
static HANDLE poll_port, poll_device;
static rt_device_control device_control;
#else
static int poll_queue = -1, wake_pipe[2] = { -1, -1 };
#endif

/* Makes what net.poll waits on, once: whether it is there. */
static int poll_ready(void) {
    net_init();
    HANDLE_LOCK();
#ifdef _WIN32
    if (!poll_port) {
        HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        rt_create_file create = (rt_create_file)(void *)GetProcAddress(ntdll, "NtCreateFile");
        device_control = (rt_device_control)(void *)GetProcAddress(ntdll, "NtDeviceIoControlFile");
        static wchar_t path[] = L"\\Device\\Afd\\Larva";
        rt_nt_name name = { (USHORT)(sizeof path - sizeof(wchar_t)), (USHORT)sizeof path, path };
        rt_nt_attributes attributes = { sizeof attributes, NULL, &name, 0, NULL, NULL };
        struct { void *status; ULONG_PTR information; } io = { 0 };
        HANDLE device = NULL;
        if (create && device_control
            && create(&device, SYNCHRONIZE, &attributes, &io, NULL, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, 1 /* FILE_OPEN */, 0, NULL, 0) >= 0) {
            HANDLE port = CreateIoCompletionPort(device, NULL, 0, 1);
            if (port) {
                poll_device = device;
                poll_port = port;
            } else
                CloseHandle(device);
        }
    }
    int ready = poll_port != NULL;
#else
    if (poll_queue < 0 && pipe(wake_pipe) == 0) {
        for (int i = 0; i < 2; i++) {
            fcntl(wake_pipe[i], F_SETFD, FD_CLOEXEC);
            sock_waits(wake_pipe[i], 0);
        }
#ifdef __linux__
        int queue = epoll_create1(EPOLL_CLOEXEC);
        struct epoll_event wake;
        memset(&wake, 0, sizeof wake);
        wake.events = EPOLLIN;
        if (queue >= 0 && epoll_ctl(queue, EPOLL_CTL_ADD, wake_pipe[0], &wake) == 0)
            poll_queue = queue;
#else
        int queue = kqueue();
        struct kevent wake;
        EV_SET(&wake, wake_pipe[0], EVFILT_READ, EV_ADD, 0, 0, NULL);
        if (queue >= 0 && kevent(queue, &wake, 1, NULL, 0, NULL) == 0) {
            fcntl(queue, F_SETFD, FD_CLOEXEC);
            poll_queue = queue;
        }
#endif
        else {
            if (queue >= 0)
                close(queue);
            close(wake_pipe[0]);
            close(wake_pipe[1]);
            wake_pipe[0] = wake_pipe[1] = -1;
        }
    }
    int ready = poll_queue >= 0;
#endif
    HANDLE_UNLOCK();
    return ready;
}

#ifdef __linux__
static int epoll_arm(int s, int64_t handle, int armed) {
    struct epoll_event event;
    memset(&event, 0, sizeof event);
    event.events = EPOLLONESHOT | (armed & 1 ? EPOLLIN | EPOLLRDHUP : 0) | (armed & 2 ? EPOLLOUT : 0);
    event.data.u64 = (uint64_t)handle;
    return epoll_ctl(poll_queue, EPOLL_CTL_MOD, s, &event) == 0 || (errno == ENOENT && epoll_ctl(poll_queue, EPOLL_CTL_ADD, s, &event) == 0);
}
#endif

LARVA_API int64_t larva_net_watch(int64_t handle, int64_t what) {
    if ((what != 1 && what != 2) || !poll_ready())
        return -1;
    HANDLE_LOCK();
    rt_socket s = sock_of(handle);
    if (s == RT_BAD_SOCKET) {
        HANDLE_UNLOCK();
        return -1;
    }
    int64_t i = handle & ~SOCKET_TAG;
    rt_watch *watch = &watch_chunks[i / IO_CHUNK][i % IO_CHUNK];
    int done = 1;
#ifdef _WIN32
    if (!(watch->armed & what)) { /* one asked for before and not told yet (its wait ended by its time limit) still holds */
        rt_asked *asked = (rt_asked *)calloc(1, sizeof(rt_asked));
        SOCKET base = s;
        DWORD size = 0;
        done = asked != NULL;
        if (done) {
            WSAIoctl(s, 0x48000022 /* SIO_BASE_HANDLE */, NULL, 0, &base, sizeof base, &size, NULL, NULL);
            asked->token = handle * 4 + what;
            asked->info.timeout.QuadPart = 0x7FFFFFFFFFFFFFFF;
            asked->info.count = 1;
            asked->info.one.handle = (HANDLE)base;
            /* To read: data, the other end's close, an abort, this end's close, a connection to accept, a failed one. */
            asked->info.one.events = what == 1 ? 0x1 | 0x8 | 0x10 | 0x20 | 0x80 | 0x100 : 0x4 | 0x10 | 0x20 | 0x100;
            LONG status = device_control(poll_device, NULL, NULL, asked, &asked->io, 0x00012024 /* IOCTL_AFD_POLL */,
                &asked->info, sizeof asked->info, &asked->info, sizeof asked->info);
            if (status < 0) {
                free(asked);
                done = 0;
            } else { /* told through the port, also when it can go on already */
                watch->armed |= (int)what;
                watch->asked[what - 1] = asked;
                if (watch->over & what)
                    CancelIoEx(poll_device, (OVERLAPPED *)&asked->io); /* told now */
            }
        }
    }
#elif defined(__linux__)
    watch->armed |= (int)what;
    done = epoll_arm(s, handle, watch->armed);
#else
    struct kevent event;
    EV_SET(&event, s, what == 1 ? EVFILT_READ : EVFILT_WRITE, EV_ADD | EV_ONESHOT, 0, 0, (void *)(intptr_t)(handle * 4 + what));
    done = kevent(poll_queue, &event, 1, NULL, 0, NULL) == 0;
    (void)watch;
#endif
    HANDLE_UNLOCK();
    return done ? 0 : -1;
}

LARVA_API int64_t larva_net_wake(void) {
    if (!poll_ready())
        return -1;
#ifdef _WIN32
    return PostQueuedCompletionStatus(poll_port, 0, 0, NULL) ? 0 : -1;
#else
    char one = 1;
    return write(wake_pipe[1], &one, 1) == 1 || sock_would_wait() ? 0 : -1;
#endif
}

/* Waits up to `timeout` ms (< 0: as long as it takes) for what was watched, and writes `handle * 4 + what` of those that can
   go on into told[0..], 8 bytes each: how many; 0 on a timeout or a wake, -1 when it cannot wait. */
LARVA_API int64_t larva_net_poll(int64_t *told, int64_t timeout) {
    if (!poll_ready())
        return -1;
    int64_t *out = told + 1;
    int64_t count = 0;
    int room = told[0] / 8 > 64 ? 64 : (int)(told[0] / 8);
    int ms = timeout < 0 ? -1 : timeout > 0x7FFFFFFE ? 0x7FFFFFFE : (int)timeout;
#ifdef _WIN32
    OVERLAPPED_ENTRY got[64];
    ULONG n = 0;
    if (room < 1)
        return -1;
    BLOCKING_ENTER();
    BOOL some = GetQueuedCompletionStatusEx(poll_port, got, (ULONG)room, &n, ms < 0 ? INFINITE : (DWORD)ms, FALSE);
    blocking_leave();
    if (!some)
        return 0;
    for (ULONG i = 0; i < n; i++) {
        rt_asked *asked = (rt_asked *)got[i].lpOverlapped;
        if (!asked)
            continue; /* a wake */
        int64_t handle = asked->token >> 2, what = asked->token & 3, index = handle & ~SOCKET_TAG;
        HANDLE_LOCK();
        rt_watch *watch = &watch_chunks[index / IO_CHUNK][index % IO_CHUNK];
        int mine = watch->asked[what - 1] == asked; /* not when the socket was closed: the handle may be another's */
        if (mine) {
            watch->asked[what - 1] = NULL;
            watch->armed &= ~(int)what;
        }
        HANDLE_UNLOCK();
        if (mine)
            out[count++] = asked->token;
        free(asked);
    }
#else
#ifdef __linux__
    struct epoll_event got[64];
    room /= 2; /* one may be told twice: it can be read and written */
#else
    struct kevent got[64];
    struct timespec limit = { ms / 1000, (long)(ms % 1000) * 1000000 };
#endif
    if (room < 1)
        return -1;
    BLOCKING_ENTER();
#ifdef __linux__
    int n = epoll_wait(poll_queue, got, room, ms);
#else
    int n = kevent(poll_queue, NULL, 0, got, room, ms < 0 ? NULL : &limit);
#endif
    blocking_leave();
    for (int i = 0; i < n; i++) {
#ifdef __linux__
        int64_t handle = (int64_t)got[i].data.u64;
#else
        int64_t handle = (int64_t)(intptr_t)got[i].udata;
#endif
        if (handle == 0) { /* a wake */
            char dropped[64];
            while (read(wake_pipe[0], dropped, sizeof dropped) > 0) { }
            continue;
        }
#ifdef __linux__
        int can = (got[i].events & ~(uint32_t)EPOLLOUT ? 1 : 0) | (got[i].events & ~(uint32_t)(EPOLLIN | EPOLLRDHUP) ? 2 : 0);
        int64_t index = handle & ~SOCKET_TAG;
        HANDLE_LOCK();
        rt_watch *watch = &watch_chunks[index / IO_CHUNK][index % IO_CHUNK];
        rt_socket s = sock_of(handle);
        can &= watch->armed;
        watch->armed &= ~can;
        if (watch->armed && s != RT_BAD_SOCKET)
            epoll_arm(s, handle, watch->armed); /* the other one is still waited for */
        HANDLE_UNLOCK();
        if (can & 1)
            out[count++] = handle * 4 + 1;
        if (can & 2)
            out[count++] = handle * 4 + 2;
#else
        out[count++] = handle;
#endif
    }
#endif
    return count;
}

LARVA_API int64_t larva_net_port(int64_t handle) {
    rt_socket s = sock_of(handle);
    if (s == RT_BAD_SOCKET)
        return -1;
    struct sockaddr_storage address;
#ifdef _WIN32
    int size = sizeof address;
#else
    socklen_t size = sizeof address;
#endif
    if (getsockname(s, (struct sockaddr *)&address, &size) != 0)
        return -1;
    return address.ss_family == AF_INET6 ? ntohs(((struct sockaddr_in6 *)&address)->sin6_port)
        : ntohs(((struct sockaddr_in *)&address)->sin_port);
}

/* A connection's setting: option 1 the receive timeout and 2 the send timeout, in milliseconds (0: none; a read that
   times out gives -1); 3 shuts down reading (value 0), writing (1) or both (2). 0, or -1. */
LARVA_API int64_t larva_net_option(int64_t handle, int64_t option, int64_t value) {
    rt_socket s = sock_of(handle);
    if (s == RT_BAD_SOCKET)
        return -1;
    if (option == 1 || option == 2) {
        int name = option == 1 ? SO_RCVTIMEO : SO_SNDTIMEO;
#ifdef _WIN32
        DWORD ms = (DWORD)(value < 0 ? 0 : value);
        return setsockopt(s, SOL_SOCKET, name, (const char *)&ms, sizeof ms) == 0 ? 0 : -1;
#else
        struct timeval time;
        time.tv_sec = (time_t)(value < 0 ? 0 : value / 1000);
        time.tv_usec = (suseconds_t)(value < 0 ? 0 : value % 1000 * 1000);
        return setsockopt(s, SOL_SOCKET, name, &time, sizeof time) == 0 ? 0 : -1;
#endif
    }
    if (option == 3) {
#ifdef _WIN32
        int how = value == 0 ? SD_RECEIVE : value == 1 ? SD_SEND : SD_BOTH;
#else
        int how = value == 0 ? SHUT_RD : value == 1 ? SHUT_WR : SHUT_RDWR;
#endif
#ifdef _WIN32
        int done = -1;
        /* What waits on it goes on and finds out, as elsewhere: Windows tells only of what the other end does, which may
           be nothing for as long as it likes. A request taken back is told through the port as any other. Under the lock, so the handle is not another connection's by then. */
        HANDLE_LOCK();
        if (sock_of(handle) == s) {
            done = shutdown(s, how) == 0 ? 0 : -1;
            int64_t i = handle & ~SOCKET_TAG;
            rt_watch *watch = &watch_chunks[i / IO_CHUNK][i % IO_CHUNK];
            watch->over |= value == 0 ? 1 : value == 1 ? 2 : 3;
            for (int k = 0; k < 2; k++)
                if ((watch->over & (1 << k)) && watch->asked[k])
                    CancelIoEx(poll_device, (OVERLAPPED *)&((rt_asked *)watch->asked[k])->io);
        }
        HANDLE_UNLOCK();
        return done;
#else
        return shutdown(s, how) == 0 ? 0 : -1;
#endif
    }
    return -1;
}

/* The address of a connection's other end as text ("203.0.113.7", "2001:db8::1"; an IPv4 client of a dual-stack listener
   as its IPv4 address) into bytes[0..]: its length, or -1. */
LARVA_API int64_t larva_net_peer(int64_t handle, int64_t *bytes) {
    rt_socket s = sock_of(handle);
    if (s == RT_BAD_SOCKET)
        return -1;
    struct sockaddr_storage address;
#ifdef _WIN32
    int size = sizeof address;
#else
    socklen_t size = sizeof address;
#endif
    if (getpeername(s, (struct sockaddr *)&address, &size) != 0)
        return -1;
    char text[64];
    text[0] = 0;
    if (address.ss_family == AF_INET6) {
        struct in6_addr *a = &((struct sockaddr_in6 *)&address)->sin6_addr;
        static const unsigned char mapped[12] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF };
        if (memcmp(a->s6_addr, mapped, 12) == 0) {
            struct in_addr four;
            memcpy(&four, a->s6_addr + 12, 4);
            inet_ntop(AF_INET, &four, text, sizeof text);
        } else
            inet_ntop(AF_INET6, a, text, sizeof text);
    } else
        inet_ntop(AF_INET, &((struct sockaddr_in *)&address)->sin_addr, text, sizeof text);
    int64_t length = (int64_t)strlen(text);
    if (length > bytes[0])
        return -1;
    memcpy(bytes + 1, text, (size_t)length);
    return length;
}

/* ── Processes (System.Diagnostics.Process) ─────────────────────────
 * A started program's handle has PROC_TAG set and indexes the process table: the process and the pipes to it. The
 * handle itself reads the program's standard output; with PROC_ERROR it reads its standard error, with PROC_INPUT it
 * writes its standard input (proc.pipe gives those). Closing the plain handle closes every pipe and the process
 * handle; closing a pipe's handle closes that pipe (the input's end: the program reads the end of its input). proc.wait
 * waits and closes the plain handle. */
#define PROC_TAG ((int64_t)1 << 41)
#define PROC_ERROR ((int64_t)1 << 39)
#define PROC_INPUT ((int64_t)1 << 38)
#ifdef _WIN32
typedef HANDLE rt_pipe;
#define RT_NO_PIPE NULL
#else
typedef int rt_pipe;
#define RT_NO_PIPE (-1)
#endif
typedef struct {
#ifdef _WIN32
    HANDLE process;
    HANDLE job;      /* the job holding it and what it starts (a memory limit or a whole tree), or NULL */
#else
    int process;     /* the pid: the system keeps it (and how it ended) until the handle is closed, so it is never another's */
    int group;       /* it leads a process group of its own, killed whole */
#endif
    rt_pipe pipes[3]; /* the write end of its standard input, the read ends of its output and its error, or none */
    int users[3];    /* threads reading or writing each one: it is closed once they are out */
    int holders;     /* threads using the slot: it is given back once they are out */
    int open;
    int64_t generation; /* how many programs had the slot before: an old handle is not the new one's */
} RtProcess;
static RtProcess *proc_chunks[IO_CHUNKS];
static volatile int64_t proc_count;
static int64_t *proc_free;
static int64_t proc_free_count, proc_free_capacity;

/* A handle's slot is its low bits; the ones above them say which of the programs that had the slot it is. */
#define PROC_SLOT (((int64_t)1 << 22) - 1)
#define PROC_GENERATIONS (((int64_t)1 << 16) - 1)

static RtProcess *proc_of(int64_t handle) {
    if (!(handle & PROC_TAG))
        return NULL;
    int64_t i = handle & PROC_SLOT;
    if (i >= proc_count)
        return NULL;
    RtProcess *p = &proc_chunks[i / IO_CHUNK][i % IO_CHUNK];
    return p->open && p->generation == ((handle >> 22) & PROC_GENERATIONS) ? p : NULL;
}

/* A handle's program, kept until proc_leave, or NULL when it was closed. */
static RtProcess *proc_enter(int64_t handle) {
    HANDLE_LOCK();
    RtProcess *p = proc_of(handle);
    if (p)
        p->holders++;
    HANDLE_UNLOCK();
    return p;
}

static void proc_leave(RtProcess *p) {
    HANDLE_LOCK();
    p->holders--;
    HANDLE_UNLOCK();
}

static void proc_pause(int milliseconds) {
#ifdef _WIN32
    Sleep((DWORD)milliseconds);
#else
    struct timespec pause = { 0, (long)milliseconds * 1000 * 1000 };
    nanosleep(&pause, NULL);
#endif
}

static int64_t proc_clock(void) {
#ifdef _WIN32
    return (int64_t)GetTickCount64();
#else
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000;
#endif
}

static int64_t proc_add(RtProcess record) {
    HANDLE_LOCK();
    int64_t index;
    if (proc_free_count > 0)
        index = proc_free[--proc_free_count];
    else {
        index = proc_count;
        int64_t chunk = index / IO_CHUNK;
        if (chunk >= IO_CHUNKS) {
            HANDLE_UNLOCK();
            return -1;
        }
        if (!proc_chunks[chunk]) {
            RtProcess *made = (RtProcess *)calloc(IO_CHUNK, sizeof(RtProcess));
            if (!made) {
                HANDLE_UNLOCK();
                return -1;
            }
            proc_chunks[chunk] = made;
        }
    }
    RtProcess *slot = &proc_chunks[index / IO_CHUNK][index % IO_CHUNK];
    record.open = 1;
    record.generation = slot->generation;
    *slot = record;
    if (index == proc_count)
        proc_count = index + 1;
    HANDLE_UNLOCK();
    return PROC_TAG | record.generation << 22 | index;
}

static void pipe_close(rt_pipe *end) {
    if (*end == RT_NO_PIPE)
        return;
#ifdef _WIN32
    CloseHandle(*end);
#else
    close(*end);
#endif
    *end = RT_NO_PIPE;
}

#ifdef _WIN32
/* Wide text helpers of their own (no C library): a character's place, a copy, names compared with case ignored. */
static const wchar_t *rt_wfind(const wchar_t *text, size_t length, wchar_t c) {
    for (size_t i = 0; i < length; i++)
        if (text[i] == c) return text + i;
    return NULL;
}

static wchar_t *rt_wdup(const wchar_t *text) {
    size_t n = wcslen(text) + 1;
    wchar_t *copy = (wchar_t *)malloc(n * sizeof(wchar_t));
    if (copy) memcpy(copy, text, n * sizeof(wchar_t));
    return copy;
}

/* <0, 0 or >0 as `a` (its first `an` characters) sorts before, with or after `b`'s first `bn`, case ignored. */
static int rt_wcompare(const wchar_t *a, size_t an, const wchar_t *b, size_t bn) {
    int order = CompareStringOrdinal(a, (int)an, b, (int)bn, TRUE);
    return order == CSTR_LESS_THAN ? -1 : order == CSTR_GREATER_THAN ? 1 : 0;
}

/* The command line's first word, quoted as CreateProcess reads it: as it is when it needs no quotes. */
static void quote_program(const wchar_t *program, wchar_t *out) {
    size_t n = wcslen(program);
    int plain = n > 0 && !rt_wfind(program, n, L' ') && !rt_wfind(program, n, L'\t') && !rt_wfind(program, n, L'"');
    if (plain) {
        memcpy(out, program, (n + 1) * sizeof(wchar_t));
        return;
    }
    out[0] = L'"';
    memcpy(out + 1, program, n * sizeof(wchar_t));
    out[n + 1] = L'"';
    out[n + 2] = 0;
}

/* This process's environment with `changes` applied (lines `NAME=value`; `NAME=` removes it), as CreateProcess takes
   it (sorted by name, case ignored, each `NAME=value\0`, then a \0); NULL when there is no memory for it. */
static wchar_t *environment_block(const wchar_t *changes) {
    int failed = 0;
    /* The entries: this process's first, then the changes, a later one replacing an earlier one of the same name. */
    size_t capacity = 64, count = 0;
    wchar_t **entries = (wchar_t **)malloc(capacity * sizeof(wchar_t *));
    if (!entries)
        return NULL;
    wchar_t *current = GetEnvironmentStringsW();
    for (wchar_t *e = current; e && *e; e += wcslen(e) + 1) {
        if (count == capacity) {
            wchar_t **grown = (wchar_t **)realloc(entries, capacity * 2 * sizeof(wchar_t *));
            if (!grown) {
                failed = 1;
                break;
            }
            entries = grown;
            capacity *= 2;
        }
        entries[count] = rt_wdup(e);
        failed |= !entries[count++];
    }
    failed |= !current;
    if (current)
        FreeEnvironmentStringsW(current);
    const wchar_t *line = changes;
    while (*line && !failed) {
        const wchar_t *end = rt_wfind(line, wcslen(line), L'\n');
        size_t length = end ? (size_t)(end - line) : wcslen(line);
        const wchar_t *equals = rt_wfind(line, length, L'=');
        if (equals && equals > line) {
            size_t name = (size_t)(equals - line);
            for (size_t i = 0; i < count; i++) {
                /* Entries like `=C:=C:\` (the current folder per drive) start with `=`: names never match them. */
                if (entries[i] && wcslen(entries[i]) > name && entries[i][name] == L'=' && rt_wcompare(entries[i], name, line, name) == 0) {
                    free(entries[i]);
                    entries[i] = NULL;
                }
            }
            if (length > name + 1) {
                if (count == capacity) {
                    wchar_t **grown = (wchar_t **)realloc(entries, capacity * 2 * sizeof(wchar_t *));
                    if (!grown) {
                        failed = 1;
                        break;
                    }
                    entries = grown;
                    capacity *= 2;
                }
                wchar_t *entry = (wchar_t *)malloc((length + 1) * sizeof(wchar_t));
                if (entry) {
                    memcpy(entry, line, length * sizeof(wchar_t));
                    entry[length] = 0;
                }
                failed |= !entry;
                entries[count++] = entry;
            }
        }
        line = end ? end + 1 : line + length;
    }
    /* The removed ones out, then sorted by name, case ignored (insertion sort: environments are small). */
    size_t kept = 0;
    for (size_t i = 0; i < count; i++)
        if (entries[i]) entries[kept++] = entries[i];
    count = kept;
    for (size_t i = 1; i < count; i++) {
        wchar_t *e = entries[i];
        size_t j = i;
        while (j > 0 && rt_wcompare(entries[j - 1], wcslen(entries[j - 1]), e, wcslen(e)) > 0) {
            entries[j] = entries[j - 1];
            j--;
        }
        entries[j] = e;
    }
    size_t total = 1;
    for (size_t i = 0; i < count; i++)
        if (entries[i]) total += wcslen(entries[i]) + 1;
    wchar_t *block = failed ? NULL : (wchar_t *)malloc(total * sizeof(wchar_t)), *out = block;
    for (size_t i = 0; i < count; i++) {
        if (!entries[i]) continue;
        size_t n = wcslen(entries[i]) + 1;
        if (block) { memcpy(out, entries[i], n * sizeof(wchar_t)); out += n; }
        free(entries[i]);
    }
    free(entries);
    if (block)
        *out = 0;
    return block;
}

/* A standard handle of this program as one the started program gets, or NULL when there is none. */
static HANDLE handed_down(DWORD which) {
    HANDLE own = GetStdHandle(which), given = NULL;
    if (!own || own == INVALID_HANDLE_VALUE || !DuplicateHandle(GetCurrentProcess(), own, GetCurrentProcess(), &given, 0, TRUE, DUPLICATE_SAME_ACCESS))
        return NULL;
    return given;
}

/* A pipe whose end `theirs` (0 the read end, 1 the write end) the started program gets. */
static int child_pipe(HANDLE *read, HANDLE *write, int theirs) {
    return CreatePipe(read, write, NULL, 0) && SetHandleInformation(theirs ? *write : *read, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
}
#else
/* A pipe no other program started meanwhile gets, its ends out of the way of the standard ones. */
static int child_pipe(int ends[2]) {
#ifdef __linux__
    if (pipe2(ends, O_CLOEXEC) != 0)
        return 0;
#else
    if (pipe(ends) != 0)
        return 0;
    fcntl(ends[0], F_SETFD, FD_CLOEXEC);
    fcntl(ends[1], F_SETFD, FD_CLOEXEC);
#endif
    int good = 1;
    for (int i = 0; i < 2; i++) {
        if (ends[i] <= 2) {
            int moved = fcntl(ends[i], F_DUPFD_CLOEXEC, 3);
            close(ends[i]);
            ends[i] = moved;
            good &= moved >= 0;
        }
    }
    return good;
}

/* In the started program: everything this one had open is closed but the standard three. */
static void close_the_rest(void) {
#if defined(__linux__) && defined(SYS_close_range)
    if (syscall(SYS_close_range, 3u, ~0u, 0u) == 0)
        return;
#endif
    long most = sysconf(_SC_OPEN_MAX);
    for (int i = 3; i < (most < 0 || most > 65536 ? 65536 : most); i++)
        close(i);
}
#endif

/* Starts `command` with `arguments` (Windows: the command line after the program, as it is; elsewhere `/bin/sh -c`
   splits `command arguments`), in `directory` ("" this program's folder), with `environment` (lines `NAME=value` that
   change this program's environment for it; "" none). Flags: 1 its standard input is a pipe (proc.pipe 0), else this
   program's; 2 its standard error has a pipe of its own (proc.pipe 2), 4 it goes into the standard output's pipe, else to
   this program's; 8 the program and what it starts are killed when the handle is closed or this program ends (Windows: a
   job). `memory` (> 0): the most memory it may commit, in bytes (Windows: the job's limit; elsewhere its address space).
   Its handle, or -1. */
LARVA_API int64_t larva_proc_spawn(const int64_t *command, const int64_t *arguments, const int64_t *directory,
                                   const int64_t *environment, int64_t flags, int64_t memory) {
    RtProcess record;
    memset(&record, 0, sizeof record);
    record.pipes[0] = record.pipes[1] = record.pipes[2] = RT_NO_PIPE;
#ifdef _WIN32
    wchar_t *program = io_text(command), *args = io_text(arguments), *folder = io_text(directory), *changes = io_text(environment);
    wchar_t *line = NULL, *block = NULL;
    HANDLE out_read = NULL, out_write = NULL, err_read = NULL, err_write = NULL, in_read = NULL, in_write = NULL, job = NULL;
    HANDLE std_in = NULL, std_err = NULL;
    LPPROC_THREAD_ATTRIBUTE_LIST attributes = NULL;
    int64_t result = -1;
    if (!program || !args || !folder || !changes)
        goto done;
    size_t pn = wcslen(program), an = wcslen(args);
    line = (wchar_t *)malloc((pn + an + 4) * sizeof(wchar_t));
    if (!line)
        goto done;
    quote_program(program, line);
    if (an) {
        size_t at = wcslen(line);
        line[at] = L' ';
        memcpy(line + at + 1, args, (an + 1) * sizeof(wchar_t));
    }
    if (!child_pipe(&out_read, &out_write, 1))
        goto done;
    if ((flags & 2) && !(flags & 4) && !child_pipe(&err_read, &err_write, 1))
        goto done;
    if ((flags & 1) && !child_pipe(&in_read, &in_write, 0))
        goto done;
    if (changes[0]) {
        block = environment_block(changes);
        if (!block)
            goto done;
    }
    if ((flags & 8) || memory > 0) {
        job = CreateJobObjectW(NULL, NULL);
        if (!job)
            goto done;
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits;
        memset(&limits, 0, sizeof limits);
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION | ((flags & 8) ? JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE : 0);
        if (memory > 0) {
            limits.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_JOB_MEMORY;
            limits.JobMemoryLimit = (SIZE_T)memory;
        }
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof limits))
            goto done;
    }
    if (!in_read)
        std_in = handed_down(STD_INPUT_HANDLE);
    if (!(flags & 4) && !err_write)
        std_err = handed_down(STD_ERROR_HANDLE);
    STARTUPINFOEXW startup;
    memset(&startup, 0, sizeof startup);
    startup.StartupInfo.cb = sizeof startup;
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = in_read ? in_read : std_in;
    startup.StartupInfo.hStdOutput = out_write;
    startup.StartupInfo.hStdError = (flags & 4) ? out_write : err_write ? err_write : std_err;
    /* It gets these and nothing else of this program: another one's pipe kept open would never end. */
    HANDLE given[3];
    DWORD givens = 0;
    given[givens++] = out_write;
    if (startup.StartupInfo.hStdInput)
        given[givens++] = startup.StartupInfo.hStdInput;
    if (startup.StartupInfo.hStdError && startup.StartupInfo.hStdError != out_write)
        given[givens++] = startup.StartupInfo.hStdError;
    SIZE_T attributes_size = 0;
    InitializeProcThreadAttributeList(NULL, 1, 0, &attributes_size);
    attributes = (LPPROC_THREAD_ATTRIBUTE_LIST)malloc(attributes_size);
    if (!attributes)
        goto done;
    if (!InitializeProcThreadAttributeList(attributes, 1, 0, &attributes_size)) {
        free(attributes);
        attributes = NULL;
        goto done;
    }
    if (!UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, given, givens * sizeof(HANDLE), NULL, NULL))
        goto done;
    startup.lpAttributeList = attributes;
    PROCESS_INFORMATION info;
    memset(&info, 0, sizeof info);
    fflush(stdout);
    DWORD creation = CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT | (job ? CREATE_SUSPENDED : 0);
    BOOL started = CreateProcessW(NULL, line, NULL, NULL, TRUE, creation, block, folder[0] ? folder : NULL, &startup.StartupInfo, &info);
    if (!started)
        goto done;
    if (job) {
        if (!AssignProcessToJobObject(job, info.hProcess)) {
            TerminateProcess(info.hProcess, 1);
            CloseHandle(info.hThread);
            CloseHandle(info.hProcess);
            goto done;
        }
        ResumeThread(info.hThread);
    }
    CloseHandle(info.hThread);
    record.process = info.hProcess;
    record.job = job;
    job = NULL;
    record.pipes[0] = in_write;
    record.pipes[1] = out_read;
    record.pipes[2] = err_read;
    result = proc_add(record);
    if (result >= 0) {
        in_write = out_read = err_read = NULL;
    } else {
        TerminateProcess(record.process, 1);
        CloseHandle(record.process);
        if (record.job)
            CloseHandle(record.job);
    }
done:
    if (out_read) CloseHandle(out_read);
    if (out_write) CloseHandle(out_write);
    if (err_read) CloseHandle(err_read);
    if (err_write) CloseHandle(err_write);
    if (in_read) CloseHandle(in_read);
    if (in_write) CloseHandle(in_write);
    if (std_in) CloseHandle(std_in);
    if (std_err) CloseHandle(std_err);
    if (job) CloseHandle(job);
    if (attributes) {
        DeleteProcThreadAttributeList(attributes);
        free(attributes);
    }
    free(program); free(args); free(folder); free(changes); free(line); free(block);
    return result;
#else
    char *program = io_text(command), *args = io_text(arguments), *folder = io_text(directory), *changes = io_text(environment);
    if (!program || !args || !folder || !changes) { free(program); free(args); free(folder); free(changes); return -1; }
    size_t pn = strlen(program), an = strlen(args);
    char *line = (char *)malloc(pn + an + 2);
    if (!line) { free(program); free(args); free(folder); free(changes); return -1; }
    memcpy(line, program, pn);
    line[pn] = an ? ' ' : 0;
    if (an) { memcpy(line + pn + 1, args, an); line[pn + 1 + an] = 0; }
    int out[2] = { -1, -1 }, err[2] = { -1, -1 }, in[2] = { -1, -1 };
    int ok = child_pipe(out);
    if (ok && (flags & 2) && !(flags & 4)) ok = child_pipe(err);
    if (ok && (flags & 1)) ok = child_pipe(in);
    pid_t pid = -1;
    if (ok) {
        fflush(stdout);
        pid = fork();
    }
    if (pid == 0) {
        if (flags & 8)
            setpgid(0, 0); /* its own process group: killed whole */
        if (memory > 0) {
            struct rlimit limit;
            limit.rlim_cur = limit.rlim_max = (rlim_t)memory;
            setrlimit(RLIMIT_AS, &limit);
        }
        dup2(out[1], 1);
        if (flags & 4)
            dup2(out[1], 2);
        else if (err[1] >= 0)
            dup2(err[1], 2);
        if (in[0] >= 0)
            dup2(in[0], 0);
        close_the_rest();
        if (folder[0] && chdir(folder) != 0)
            _exit(127);
        for (char *change = changes; *change;) {
            char *end = strchr(change, '\n');
            if (end) *end = 0;
            char *equals = strchr(change, '=');
            if (equals && equals > change) {
                *equals = 0;
                if (equals[1]) setenv(change, equals + 1, 1); else unsetenv(change);
            }
            if (!end) break;
            change = end + 1;
        }
        execl("/bin/sh", "sh", "-c", line, (char *)NULL);
        _exit(127);
    }
    if (out[1] >= 0) close(out[1]);
    if (err[1] >= 0) close(err[1]);
    if (in[0] >= 0) close(in[0]);
    free(program); free(args); free(folder); free(changes); free(line);
    if (pid < 0) {
        if (out[0] >= 0) close(out[0]);
        if (err[0] >= 0) close(err[0]);
        if (in[1] >= 0) close(in[1]);
        return -1;
    }
    if (flags & 8)
        setpgid(pid, pid); /* here too: whichever comes first, before anything ends it */
    if (in[1] >= 0) {
        fcntl(in[1], F_SETFL, fcntl(in[1], F_GETFL) | O_NONBLOCK); /* what it does not read is waited for with poll */
#ifdef F_SETNOSIGPIPE
        fcntl(in[1], F_SETNOSIGPIPE, 1);
#endif
    }
    record.process = pid;
    record.group = (flags & 8) != 0;
    record.pipes[0] = in[1];
    record.pipes[1] = out[0];
    record.pipes[2] = err[0];
    int64_t handle = proc_add(record);
    if (handle < 0) {
        kill(record.group ? -pid : pid, SIGKILL);
        while (waitpid(pid, NULL, 0) < 0 && errno == EINTR) { }
        for (int i = 0; i < 3; i++)
            pipe_close(&record.pipes[i]);
    }
    return handle;
#endif
}

LARVA_API int64_t larva_proc_start(const int64_t *command, const int64_t *arguments) {
    int64_t none[1] = { 0 };
    return larva_proc_spawn(command, arguments, none, none, 0, 0);
}

/* The handle of one of a started program's pipes: 0 its standard input (write to it; closing it ends the program's input),
   2 its standard error (read it); 1 its standard output (the handle itself). -1 when it has no such pipe. */
LARVA_API int64_t larva_proc_pipe(int64_t handle, int64_t which) {
    if (handle & (PROC_ERROR | PROC_INPUT))
        return -1;
    HANDLE_LOCK();
    RtProcess *p = proc_of(handle);
    int there = p && which >= 0 && which <= 2 && (which == 1 || p->pipes[which] != RT_NO_PIPE);
    HANDLE_UNLOCK();
    return !there ? -1 : which == 0 ? handle | PROC_INPUT : which == 2 ? handle | PROC_ERROR : handle;
}

/* One of a program's pipes, kept open until pipe_leave, or none when it was closed. */
static RtProcess *pipe_enter(int64_t handle, int which, rt_pipe *end) {
    HANDLE_LOCK();
    RtProcess *p = proc_of(handle);
    *end = p ? p->pipes[which] : RT_NO_PIPE;
    if (p && *end != RT_NO_PIPE) {
        p->holders++;
        p->users[which]++;
    } else {
        p = NULL;
    }
    HANDLE_UNLOCK();
    return p;
}

static void pipe_leave(RtProcess *p, int which) {
    HANDLE_LOCK();
    p->users[which]--;
    p->holders--;
    HANDLE_UNLOCK();
}

/* Closes one of a program's pipes: whoever reads or writes it on another thread is told it is over first. Called with the
   slot held and the thread counted as waiting (BLOCKING_ENTER). */
static void pipe_shut(RtProcess *p, int which) {
    HANDLE_LOCK();
    rt_pipe end = p->pipes[which];
    p->pipes[which] = RT_NO_PIPE;
    int busy = p->users[which];
    HANDLE_UNLOCK();
    if (end == RT_NO_PIPE)
        return;
    while (busy) {
#ifdef _WIN32
        CancelIoEx(end, NULL);
#endif
        proc_pause(1);
        HANDLE_LOCK();
        busy = p->users[which];
        HANDLE_UNLOCK();
    }
    pipe_close(&end);
}

#ifndef _WIN32
/* Waits until a pipe can be read or written, or was closed by another thread: whether it can. */
static int pipe_ready(RtProcess *p, int which, rt_pipe end, short what) {
    for (;;) {
        struct pollfd entry = { end, what, 0 };
        int ready = poll(&entry, 1, 50);
        if (ready > 0)
            return 1;
        if (ready < 0 && errno != EINTR)
            return 0;
        HANDLE_LOCK();
        int closed = p->pipes[which] == RT_NO_PIPE;
        HANDLE_UNLOCK();
        if (closed)
            return 0;
    }
}

/* write, with no SIGPIPE for this program when the other end is gone (it would end it): EPIPE says so. */
static ssize_t quiet_write(int end, const char *bytes, size_t count) {
#ifdef F_SETNOSIGPIPE
    return write(end, bytes, count);
#else
    sigset_t broken, before, waiting;
    sigemptyset(&broken);
    sigaddset(&broken, SIGPIPE);
    sigpending(&waiting);
    pthread_sigmask(SIG_BLOCK, &broken, &before);
    ssize_t wrote = write(end, bytes, count);
    int kept = errno;
    if (wrote < 0 && kept == EPIPE && !sigismember(&waiting, SIGPIPE)) {
        struct timespec none = { 0, 0 };
        while (sigtimedwait(&broken, NULL, &none) < 0 && errno == EINTR) { }
    }
    pthread_sigmask(SIG_SETMASK, &before, NULL);
    errno = kept;
    return wrote;
#endif
}
#endif

static int64_t proc_read(int64_t handle, int64_t *bytes, int64_t offset, int64_t count) {
    if (offset < 0 || count < 0 || offset + count > bytes[0] || (handle & PROC_INPUT))
        return -1;
    if (count == 0)
        return 0;
    int which = (handle & PROC_ERROR) ? 2 : 1;
    rt_pipe from;
    RtProcess *p = pipe_enter(handle, which, &from);
    if (!p)
        return -1;
    int64_t got;
    BLOCKING_ENTER();
#ifdef _WIN32
    DWORD read = 0;
    if (ReadFile(from, (char *)(bytes + 1) + offset, (DWORD)(count > 0x7FFFFFFF ? 0x7FFFFFFF : count), &read, NULL))
        got = read;
    else
        got = GetLastError() == ERROR_BROKEN_PIPE ? 0 : -1;
#else
    do
        got = pipe_ready(p, which, from, POLLIN) ? read(from, (char *)(bytes + 1) + offset, (size_t)count) : -2;
    while (got == -1 && errno == EINTR);
    if (got < 0)
        got = -1;
#endif
    pipe_leave(p, which);
    blocking_leave();
    return got;
}

static int64_t proc_write(int64_t handle, const int64_t *bytes, int64_t offset, int64_t count) {
    if (!(handle & PROC_INPUT) || offset < 0 || count < 0 || offset + count > bytes[0])
        return -1;
    rt_pipe to;
    RtProcess *p = pipe_enter(handle, 0, &to);
    if (!p)
        return -1;
    int64_t done = 0;
    BLOCKING_ENTER();
    while (done < count) {
#ifdef _WIN32
        DWORD wrote = 0;
        if (!WriteFile(to, (const char *)(bytes + 1) + offset + done, (DWORD)(count - done > 0x7FFFFFFF ? 0x7FFFFFFF : count - done), &wrote, NULL) || wrote == 0) {
            done = -1;
            break;
        }
        done += wrote;
#else
        ssize_t wrote = quiet_write(to, (const char *)(bytes + 1) + offset + done, (size_t)(count - done));
        if (wrote > 0) {
            done += wrote;
        } else if (wrote < 0 && errno != EINTR && (errno != EAGAIN || !pipe_ready(p, 0, to, POLLOUT))) {
            done = -1;
            break;
        }
#endif
    }
    pipe_leave(p, 0);
    blocking_leave();
    return done;
}

static int64_t proc_close(int64_t handle) {
    HANDLE_LOCK();
    RtProcess *p = proc_of(handle);
    if (!p) {
        HANDLE_UNLOCK();
        return -1;
    }
    int whole = !(handle & (PROC_INPUT | PROC_ERROR));
    if (whole)
        p->open = 0; /* nobody else gets in: the rest is this thread's */
    else
        p->holders++;
    HANDLE_UNLOCK();
    BLOCKING_ENTER();
    if (!whole) {
        pipe_shut(p, (handle & PROC_INPUT) ? 0 : 2);
        proc_leave(p);
        blocking_leave();
        return 0;
    }
    for (int i = 0; i < 3; i++)
        pipe_shut(p, i);
    for (;;) {
        HANDLE_LOCK();
        int held = p->holders;
        HANDLE_UNLOCK();
        if (!held)
            break;
        proc_pause(1);
    }
#ifdef _WIN32
    CloseHandle(p->process);
    if (p->job)
        CloseHandle(p->job); /* kills what is left in it */
#else
    if (p->group)
        kill(-p->process, SIGKILL); /* what is left of what it started */
    while (waitpid(p->process, NULL, p->group ? 0 : WNOHANG) < 0 && errno == EINTR) { } /* only now is its pid given back */
#endif
    HANDLE_LOCK();
    p->generation = (p->generation + 1) & PROC_GENERATIONS;
    free_push(&proc_free, &proc_free_count, &proc_free_capacity, handle & PROC_SLOT);
    HANDLE_UNLOCK();
    blocking_leave();
    return 0;
}

/* Waits up to `milliseconds` (< 0: as long as it takes) for the program to end: its exit code (-1 when unknown, 128 and the
   signal's number when one ended it), or -2 while it runs. The handle stays open, and any thread may ask. */
LARVA_API int64_t larva_proc_poll(int64_t handle, int64_t milliseconds) {
    RtProcess *p = proc_enter(handle);
    if (!p)
        return -1;
    int64_t code = -2, since = proc_clock();
    BLOCKING_ENTER();
#ifndef _WIN32
    int pause = 1;
#endif
    for (;;) {
        int64_t left = milliseconds < 0 ? 50 : milliseconds - (proc_clock() - since);
        if (left < 0)
            left = 0;
#ifdef _WIN32
        DWORD waited = WaitForSingleObject(p->process, (DWORD)(left > 50 ? 50 : left));
        if (waited == WAIT_OBJECT_0) {
            DWORD exit_code = 0;
            code = GetExitCodeProcess(p->process, &exit_code) ? (int32_t)exit_code : -1;
            break;
        }
        if (waited != WAIT_TIMEOUT) {
            code = -1;
            break;
        }
#else
        /* Looked at, not taken (WNOWAIT): every thread that asks is told the same, and the pid stays its own. */
        siginfo_t info;
        memset(&info, 0, sizeof info);
        if (waitid(P_PID, (id_t)p->process, &info, WEXITED | WNOWAIT | WNOHANG) != 0) {
            if (errno == EINTR)
                continue;
            code = -1;
            break;
        }
        if (info.si_pid != 0) {
            code = info.si_code == CLD_EXITED ? info.si_status : 128 + info.si_status;
            break;
        }
        if (left > 0) {
            proc_pause(left < pause ? (int)left : pause);
            pause = pause < 20 ? pause * 2 : 20;
        }
#endif
        HANDLE_LOCK();
        int closed = !p->open;
        HANDLE_UNLOCK();
        if (closed) {
            code = -1;
            break;
        }
        if (left == 0)
            break;
    }
    proc_leave(p);
    blocking_leave();
    return code;
}

/* Ends the program (and, when it was started with flag 8, what it started, even once it has ended itself): 0, or -1. */
LARVA_API int64_t larva_proc_kill(int64_t handle) {
    RtProcess *p = proc_enter(handle);
    if (!p)
        return -1;
#ifdef _WIN32
    int done = p->job ? TerminateJobObject(p->job, 137) : TerminateProcess(p->process, 137);
#else
    int done = kill(p->group ? -p->process : p->process, SIGKILL) == 0;
#endif
    proc_leave(p);
    return done ? 0 : -1;
}

/* ── A program that runs until it is told to end ─────────────────────
   host.start listens for it: Ctrl+C and its kin, SIGTERM and, on Windows, the service manager's stop, when it is what started
   the program. Nothing of the program runs on the threads those come on: they set an event that host.wait waits for. */
#ifdef _WIN32
static HANDLE host_told, host_over, host_ready;
static SERVICE_STATUS_HANDLE host_status;
static wchar_t *host_name;
static int host_is_service;

typedef BOOL(WINAPI *HostDispatch)(const SERVICE_TABLE_ENTRYW *);
typedef SERVICE_STATUS_HANDLE(WINAPI *HostRegister)(LPCWSTR, LPHANDLER_FUNCTION_EX, LPVOID);
typedef BOOL(WINAPI *HostReport)(SERVICE_STATUS_HANDLE, LPSERVICE_STATUS);
static HostDispatch host_dispatch;
static HostRegister host_register;
static HostReport host_report;

static void host_say(DWORD state, DWORD code, DWORD wait) {
    SERVICE_STATUS status;
    memset(&status, 0, sizeof status);
    status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    status.dwCurrentState = state;
    status.dwControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0;
    status.dwWin32ExitCode = code ? ERROR_SERVICE_SPECIFIC_ERROR : 0;
    status.dwServiceSpecificExitCode = code;
    status.dwWaitHint = wait;
    if (host_status)
        host_report(host_status, &status);
}

static DWORD WINAPI host_control(DWORD control, DWORD type, LPVOID data, LPVOID context) {
    (void)type;
    (void)data;
    (void)context;
    if (control == SERVICE_CONTROL_STOP || control == SERVICE_CONTROL_SHUTDOWN) {
        host_say(SERVICE_STOP_PENDING, 0, 30000);
        SetEvent(host_told);
        return 0;
    }
    return control == SERVICE_CONTROL_INTERROGATE ? 0 : ERROR_CALL_NOT_IMPLEMENTED;
}

static void WINAPI host_main(DWORD count, LPWSTR *names) {
    (void)count;
    (void)names;
    host_status = host_register(host_name, host_control, NULL);
    host_say(SERVICE_RUNNING, 0, 0);
    host_is_service = 1;
    SetEvent(host_ready);
}

/* The thread the service manager talks to: it ends at once when the program is no service. */
static DWORD WINAPI host_thread(LPVOID unused) {
    (void)unused;
    SERVICE_TABLE_ENTRYW table[2] = { { host_name, host_main }, { NULL, NULL } };
    host_dispatch(table);
    SetEvent(host_ready);
    return 0;
}

static BOOL WINAPI host_console(DWORD event) {
    SetEvent(host_told);
    /* After these the system ends the program when this returns: it is let finish first. */
    if (event != CTRL_C_EVENT && event != CTRL_BREAK_EVENT)
        WaitForSingleObject(host_over, 10000);
    return TRUE;
}

LARVA_API int64_t larva_host_start(const int64_t *name) {
    if (host_told)
        return host_is_service;
    host_told = CreateEventW(NULL, TRUE, FALSE, NULL);
    host_over = CreateEventW(NULL, TRUE, FALSE, NULL);
    host_ready = CreateEventW(NULL, TRUE, FALSE, NULL);
    SetConsoleCtrlHandler(host_console, TRUE);
    host_name = io_text(name);
    if (!host_name || !*host_name)
        return 0;
    HMODULE library = LoadLibraryW(L"advapi32.dll");
    if (!library)
        return 0;
    host_dispatch = (HostDispatch)(void *)GetProcAddress(library, "StartServiceCtrlDispatcherW");
    host_register = (HostRegister)(void *)GetProcAddress(library, "RegisterServiceCtrlHandlerExW");
    host_report = (HostReport)(void *)GetProcAddress(library, "SetServiceStatus");
    if (!host_dispatch || !host_register || !host_report)
        return 0;
    HANDLE thread = CreateThread(NULL, 0, host_thread, NULL, 0, NULL);
    if (!thread)
        return 0;
    CloseHandle(thread);
    BLOCKING_ENTER();
    WaitForSingleObject(host_ready, INFINITE);
    blocking_leave();
    return host_is_service;
}

LARVA_API int64_t larva_host_wait(int64_t milliseconds) {
    BLOCKING_ENTER();
    DWORD wait = milliseconds < 0 ? INFINITE : milliseconds > 0x7FFFFFFF ? 0x7FFFFFFF : (DWORD)milliseconds;
    int told = WaitForSingleObject(host_told, wait) == WAIT_OBJECT_0;
    if (!host_told)
        Sleep(wait);
    blocking_leave();
    return told;
}

LARVA_API int64_t larva_host_end(int64_t code) {
    if (host_is_service)
        host_say(SERVICE_STOPPED, (DWORD)code, 0);
    if (host_over)
        SetEvent(host_over);
    return 0;
}
#else
static int host_pipe[2] = { -1, -1 };

static void host_signal(int number) {
    (void)number;
    int kept = errno;
    ssize_t written = write(host_pipe[1], "x", 1);
    (void)written;
    errno = kept;
}

LARVA_API int64_t larva_host_start(const int64_t *name) {
    (void)name;
    if (host_pipe[0] >= 0 || pipe(host_pipe) != 0)
        return 0;
    fcntl(host_pipe[0], F_SETFD, FD_CLOEXEC);
    fcntl(host_pipe[1], F_SETFD, FD_CLOEXEC);
    struct sigaction action;
    memset(&action, 0, sizeof action);
    action.sa_handler = host_signal;
    action.sa_flags = SA_RESTART;
    sigaction(SIGTERM, &action, NULL);
    sigaction(SIGINT, &action, NULL);
    return 0;
}

LARVA_API int64_t larva_host_wait(int64_t milliseconds) {
    struct pollfd entry = { host_pipe[0], POLLIN, 0 };
    BLOCKING_ENTER();
    int ready;
    do
        ready = poll(&entry, 1, milliseconds < 0 ? -1 : milliseconds > 0x7FFFFFFF ? 0x7FFFFFFF : (int)milliseconds);
    while (ready < 0 && errno == EINTR);
    blocking_leave();
    return ready > 0;  /* what was written stays there: told once, told for ever */
}

LARVA_API int64_t larva_host_end(int64_t code) {
    (void)code;
    return 0;
}
#endif

/* Waits for the program to end: its exit code (-1 when unknown); the handle is closed. */
LARVA_API int64_t larva_proc_wait(int64_t handle) {
    int64_t code = larva_proc_poll(handle & ~(PROC_ERROR | PROC_INPUT), -1);
    proc_close(handle & ~(PROC_ERROR | PROC_INPUT));
    return code;
}

/* The files open, in chunks that never move (a thread reads its own while another opens one), under HANDLE_LOCK to take or
   give back a slot. Handle 3 is the first. */
static RtStream *stream_chunks[IO_CHUNKS];
static int64_t stream_count;
static int64_t *stream_free, stream_free_count, stream_free_capacity;

static RtStream *stream_slot(int64_t handle) {
    int64_t i = handle - 3;
    return i >= 0 && i < stream_count ? &stream_chunks[i / IO_CHUNK][i % IO_CHUNK] : NULL;
}

static FILE *stream_of(int64_t handle) {
    if (handle == 0) return stdin;
    if (handle == 1) return stdout;
    if (handle == 2) return stderr;
    RtStream *slot = stream_slot(handle);
    return slot ? slot->file : NULL;
}

static int64_t stream_add(FILE *file) {
    HANDLE_LOCK();
    int64_t index = stream_free_count > 0 ? stream_free[--stream_free_count] : stream_count;
    if (index == stream_count) {
        int64_t chunk = index / IO_CHUNK;
        if (chunk < IO_CHUNKS && !stream_chunks[chunk])
            stream_chunks[chunk] = (RtStream *)calloc(IO_CHUNK, sizeof(RtStream));
        if (chunk >= IO_CHUNKS || !stream_chunks[chunk]) {
            HANDLE_UNLOCK();
            fclose(file);
            return -1;
        }
    }
    RtStream *slot = &stream_chunks[index / IO_CHUNK][index % IO_CHUNK];
    slot->file = file;
    slot->last = 0;
    if (index == stream_count)
        stream_count = index + 1;
    HANDLE_UNLOCK();
    return index + 3;
}

/* Mode bits: 1 read, 2 write, 4 create, 8 truncate, 16 append, 32 only a new file. A handle, or -1. */
LARVA_API int64_t larva_stream_open(const int64_t *path, int64_t mode) {
    int read = (mode & 1) != 0, write = (mode & 2) != 0;
#ifdef _WIN32
    wchar_t *name = io_text(path);
    if (!name)
        return -1;
    int exists = GetFileAttributesW(name) != INVALID_FILE_ATTRIBUTES;
#else
    char *name = io_text(path);
    if (!name)
        return -1;
    FILE *probe = fopen(name, "rb");
    int exists = probe != NULL;
    if (probe)
        fclose(probe);
#endif
    if (((mode & 32) && exists) || (!exists && !(mode & 4))) {
        free(name);
        return -1;
    }
    const char *how = (mode & 16) ? (read ? "a+b" : "ab")
        : ((mode & 8) || !exists) ? (read ? "w+b" : "wb")
        : (write ? "r+b" : "rb");
#ifdef _WIN32
    wchar_t wide[4] = { 0 };
    for (int i = 0; i < 3 && how[i]; i++)
        wide[i] = (wchar_t)how[i];
    FILE *file = _wfopen(name, wide);
#else
    FILE *file = fopen(name, how);
#endif
    free(name);
    if (!file)
        return -1;
    return stream_add(file);
}

LARVA_API int64_t larva_stream_close(int64_t handle) {
    if (handle & PROC_TAG)
        return proc_close(handle);
    if (handle & SOCKET_TAG)
        return sock_close(handle);
    if (handle < 3)
        return 0;
    HANDLE_LOCK();
    FILE *file = stream_of(handle);
    if (file) {
        stream_slot(handle)->file = NULL;
        free_push(&stream_free, &stream_free_count, &stream_free_capacity, handle - 3);
    }
    HANDLE_UNLOCK();
    if (!file)
        return -1;
    return fclose(file) == 0 ? 0 : -1;
}

/* Reads up to `count` bytes into bytes[offset..]: how many (0 at the end), or -1. */
LARVA_API int64_t larva_stream_read(int64_t handle, int64_t *bytes, int64_t offset, int64_t count) {
    if (handle & PROC_TAG) {
        return proc_read(handle, bytes, offset, count);
    }
    if (handle & SOCKET_TAG) {
        rt_socket s = sock_of(handle);
        if (s == RT_BAD_SOCKET || offset < 0 || count < 0 || offset + count > bytes[0])
            return -1;
        if (count == 0)
            return 0;
        BLOCKING_ENTER();
        int64_t got;
        while ((got = recv(s, (char *)(bytes + 1) + offset, (int)(count > 0x7FFFFFFF ? 0x7FFFFFFF : count), 0)) < 0 && sock_wait_again(s, 0)) { }
        blocking_leave();
        return got < 0 ? -1 : got;
    }
    FILE *file = stream_of(handle);
    if (!file || offset < 0 || count < 0 || offset + count > bytes[0])
        return -1;
    if (handle == 0)
        fflush(stdout);
    else if (handle >= 3) {
        if (stream_slot(handle)->last == 2)
            fseek(file, 0, SEEK_CUR); /* a read after a write */
        stream_slot(handle)->last = 1;
    }
    BLOCKING_ENTER();  /* the standard input waits for the user; a file for the disk */
    size_t read = fread((uint8_t *)(bytes + 1) + offset, 1, (size_t)count, file);
    blocking_leave();
    return read == 0 && ferror(file) ? -1 : (int64_t)read;
}

/* Writes bytes[offset..offset+count]: how many, or -1. */
LARVA_API int64_t larva_stream_write(int64_t handle, const int64_t *bytes, int64_t offset, int64_t count) {
    if (handle & PROC_TAG) {
        return proc_write(handle, bytes, offset, count);
    }
    if (handle & SOCKET_TAG) {
        rt_socket s = sock_of(handle);
        if (s == RT_BAD_SOCKET || offset < 0 || count < 0 || offset + count > bytes[0])
            return -1;
        int64_t done = 0;
        BLOCKING_ENTER();
        while (done < count) {
            int64_t sent = send(s, (const char *)(bytes + 1) + offset + done, (int)(count - done > 0x7FFFFFFF ? 0x7FFFFFFF : count - done), RT_SEND_FLAGS);
            if (sent < 0 && sock_wait_again(s, 1))
                continue;
            if (sent <= 0) {
                done = -1;
                break;
            }
            done += sent;
        }
        blocking_leave();
        return done;
    }
    FILE *file = stream_of(handle);
    if (!file || handle == 0 || offset < 0 || count < 0 || offset + count > bytes[0])
        return -1;
    if (handle >= 3) {
        if (stream_slot(handle)->last == 1)
            fseek(file, 0, SEEK_CUR); /* a write after a read */
        stream_slot(handle)->last = 2;
    }
    BLOCKING_ENTER();
    size_t written = fwrite((const uint8_t *)(bytes + 1) + offset, 1, (size_t)count, file);
    blocking_leave();
    return written == (size_t)count ? (int64_t)written : -1;
}

/* Moves to `offset` from the start (0), the current position (1) or the end (2): the new position, or -1. */
LARVA_API int64_t larva_stream_seek(int64_t handle, int64_t offset, int64_t origin) {
    if (handle & (SOCKET_TAG | PROC_TAG))
        return -1;
    FILE *file = handle >= 3 ? stream_of(handle) : NULL;
    if (!file)
        return -1;
    int whence = origin == 0 ? SEEK_SET : origin == 1 ? SEEK_CUR : SEEK_END;
    stream_slot(handle)->last = 0;
#ifdef _WIN32
    if (_fseeki64(file, offset, whence) != 0)
        return -1;
    return _ftelli64(file);
#else
    if (fseeko(file, (off_t)offset, whence) != 0)
        return -1;
    return (int64_t)ftello(file);
#endif
}

LARVA_API int64_t larva_stream_length(int64_t handle) {
    if (handle & (SOCKET_TAG | PROC_TAG))
        return -1;
    FILE *file = handle >= 3 ? stream_of(handle) : NULL;
    if (!file)
        return -1;
    fflush(file);
#ifdef _WIN32
    int64_t at = _ftelli64(file);
    _fseeki64(file, 0, SEEK_END);
    int64_t end = _ftelli64(file);
    _fseeki64(file, at, SEEK_SET);
#else
    int64_t at = (int64_t)ftello(file);
    fseeko(file, 0, SEEK_END);
    int64_t end = (int64_t)ftello(file);
    fseeko(file, (off_t)at, SEEK_SET);
#endif
    return end;
}

LARVA_API int64_t larva_stream_flush(int64_t handle) {
    if (handle & (SOCKET_TAG | PROC_TAG))
        return 0;
    FILE *file = stream_of(handle);
    return file && fflush(file) == 0 ? 0 : -1;
}

/* ── Floating point (System.Math): floats travel as their bits ──────────────────────── */

static double from_bits(int64_t bits) {
    double value;
    memcpy(&value, &bits, sizeof value);
    return value;
}

static int64_t to_bits(double value) {
    int64_t bits;
    memcpy(&bits, &value, sizeof bits);
    return bits;
}

LARVA_API int64_t larva_math_sqrt(int64_t x) { return to_bits(sqrt(from_bits(x))); }
LARVA_API int64_t larva_math_sin(int64_t x) { return to_bits(sin(from_bits(x))); }
LARVA_API int64_t larva_math_cos(int64_t x) { return to_bits(cos(from_bits(x))); }
LARVA_API int64_t larva_math_tan(int64_t x) { return to_bits(tan(from_bits(x))); }
LARVA_API int64_t larva_math_asin(int64_t x) { return to_bits(asin(from_bits(x))); }
LARVA_API int64_t larva_math_acos(int64_t x) { return to_bits(acos(from_bits(x))); }
LARVA_API int64_t larva_math_atan(int64_t x) { return to_bits(atan(from_bits(x))); }
LARVA_API int64_t larva_math_exp(int64_t x) { return to_bits(exp(from_bits(x))); }
LARVA_API int64_t larva_math_log(int64_t x) { return to_bits(log(from_bits(x))); }
LARVA_API int64_t larva_math_log10(int64_t x) { return to_bits(log10(from_bits(x))); }
LARVA_API int64_t larva_math_floor(int64_t x) { return to_bits(floor(from_bits(x))); }
LARVA_API int64_t larva_math_ceil(int64_t x) { return to_bits(ceil(from_bits(x))); }
LARVA_API int64_t larva_math_atan2(int64_t x, int64_t y) { return to_bits(atan2(from_bits(x), from_bits(y))); }
LARVA_API int64_t larva_math_pow(int64_t x, int64_t y) { return to_bits(pow(from_bits(x), from_bits(y))); }
LARVA_API int64_t larva_f64_bits(int64_t bits) { return bits; }
LARVA_API int64_t larva_f64_from_bits(int64_t bits) { return bits; }

/* ── Time (System.Threading.Tasks) ──────────────────────────────────── */

/* A monotonic clock in milliseconds, from an arbitrary start. */
LARVA_API int64_t larva_time_now(void) {
#ifdef _WIN32
    LARGE_INTEGER counter, frequency;
    QueryPerformanceCounter(&counter);
    QueryPerformanceFrequency(&frequency);
    return (int64_t)(counter.QuadPart / (frequency.QuadPart / 1000));
#else
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000;
#endif
}

/* The calendar clock: now in 100-nanosecond ticks since 1970-01-01 UTC. */
LARVA_API int64_t larva_time_utc(void) {
#ifdef _WIN32
    FILETIME now;
    GetSystemTimePreciseAsFileTime(&now);
    return (int64_t)(((uint64_t)now.dwHighDateTime << 32) | now.dwLowDateTime) - 116444736000000000LL;
#else
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    return (int64_t)now.tv_sec * 10000000 + now.tv_nsec / 100;
#endif
}

/* The local time zone's offset from UTC in seconds (east positive) at a moment, in seconds since 1970 UTC. */
LARVA_API int64_t larva_time_offset(int64_t seconds) {
#ifdef _WIN32
    /* Windows dates start in 1601 and end in 30827: moments outside use the nearest end's rules. */
    if (seconds < -11644473600LL + 86400)
        seconds = -11644473600LL + 86400;
    if (seconds > 253402300799LL)
        seconds = 253402300799LL;
    int64_t ticks = seconds * 10000000 + 116444736000000000LL;
    FILETIME utc, local;
    SYSTEMTIME u, l;
    utc.dwLowDateTime = (DWORD)ticks;
    utc.dwHighDateTime = (DWORD)((uint64_t)ticks >> 32);
    if (!FileTimeToSystemTime(&utc, &u) || !SystemTimeToTzSpecificLocalTime(NULL, &u, &l) || !SystemTimeToFileTime(&l, &local))
        return 0;
    int64_t localTicks = (int64_t)(((uint64_t)local.dwHighDateTime << 32) | local.dwLowDateTime);
    return (localTicks - ticks) / 10000000;
#else
    time_t moment = (time_t)seconds;
    struct tm local;
    if (!localtime_r(&moment, &local))
        return 0;
    return (int64_t)local.tm_gmtoff;
#endif
}

/* A monotonic clock in nanoseconds, from an arbitrary start. */
LARVA_API int64_t larva_time_precise(void) {
#ifdef _WIN32
    static int64_t frequency;
    LARGE_INTEGER counter;
    if (frequency == 0) {
        LARGE_INTEGER f;
        QueryPerformanceFrequency(&f);
        frequency = f.QuadPart;
    }
    QueryPerformanceCounter(&counter);
    int64_t c = counter.QuadPart;
    return c / frequency * 1000000000LL + c % frequency * 1000000000LL / frequency;
#else
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000000000LL + now.tv_nsec;
#endif
}


LARVA_API void larva_time_sleep(int64_t milliseconds) {
    if (milliseconds <= 0)
        return;
    fflush(stdout);
    BLOCKING_ENTER();
#ifdef _WIN32
    Sleep((DWORD)milliseconds);
#else
    struct timespec wait = { (time_t)(milliseconds / 1000), (long)(milliseconds % 1000) * 1000000 };
    nanosleep(&wait, NULL);
#endif
    blocking_leave();
}


/* ── Threads (System.Threading) ────────────────────────────────────── */

/* Moves the only running thread's block back to larva_heap (inline allocation again), or a thread's out of it. */
static void adopt_shared_heap(void) {
    LarvaThread *me = current_record();
    if (shared_heap || threads_alive != 1)
        return;
    close_block(&larva_heap, &current_block);
    larva_heap.cursor = me->heap.cursor;
    larva_heap.limit = me->heap.limit;
    current_block = me->block;
    me->heap.cursor = me->heap.limit = NULL;
    me->block = (size_t)-1;
    shared_heap = 1;
    update_fast();
}

static void leave_shared_heap(LarvaThread *me) {
    if (!shared_heap)
        return;
    me->heap.cursor = larva_heap.cursor;
    me->heap.limit = larva_heap.limit;
    me->block = current_block;
    larva_heap.cursor = larva_heap.limit = NULL;
    current_block = (size_t)-1;
    shared_heap = 0;
    larva_heap.fast = 0;
}

/*
 * A safepoint with threads: stops for another thread's collection, or runs one with every other thread stopped. Locks are
 * taken in one order everywhere: the runtime's (rt_lock) before the world's, never the other way round.
 */
#ifdef _WIN32
static __declspec(noinline) void threaded_poll(void) {
#else
static __attribute__((noinline)) void threaded_poll(void) {
#endif
    poll_calls++;
    if (stop_world) {
        STOP_HERE();
        return;
    }
    if (finalizing != 0 || in_custom)
        return;
    if (!collection_due()) {
        if (threads_alive == 1 && !shared_heap) {
            int locked = rt_enter();
            adopt_shared_heap();
            rt_leave(locked);
        }
        update_poll_pending();
        return;
    }
    LOCK(world_lock);
    if (stop_world) {
        UNLOCK(world_lock);
        STOP_HERE();
        return;
    }
    /* This thread collects: every other one stops first (it does not count itself while it waits). */
    stop_world = 1;
    world_stopper = current_record();
    larva_poll_pending = 1;
    RUNNING_ADD(-1);  /* a full barrier: entering threads see stop_world, or this sees them in running_count */
    while (running_count > 0)
        WAIT(world_stopped, world_lock);
    UNLOCK(world_lock);
    int locked = rt_enter();
    collect(1);
    collect_requested = 0;
    if (threads_alive == 1)
        adopt_shared_heap();
    rt_leave(locked);
    LOCK(world_lock);
    world_stopper = NULL;
    stop_world = 0;
    RUNNING_ADD(1);
    update_poll_pending();
    WAKE_ALL(world_resumed);
    UNLOCK(world_lock);
    run_finalizers();
}

/* The first thread: locks made, the main thread's record listed. */
static void threads_init(void) {
    lock_init(&rt_lock);
    lock_init(&world_lock);
#ifdef _WIN32
    InitializeConditionVariable(&world_stopped);
    InitializeConditionVariable(&world_resumed);
    ULONG_PTR low, high;
    GetCurrentThreadStackLimits(&low, &high);
    main_record.stack_high = (uintptr_t)high;
#else
    main_record.stack_high = stack_top();
#endif
    this_thread = &main_record;
    thread_list = &main_record;
    running_count = 1;
    FULL_FENCE();
    threading = 1;
}

#ifdef _WIN32
/*
 * Throwing (Windows x64). RaiseException enters the kernel before the dispatcher even looks for a handler, which costs
 * most of a throw. larva_raise does the first pass itself instead: it walks the frames with the unwind tables, and where
 * a frame is handled by __C_specific_handler (Larva code, the runtime's own __try) it reads the scope table and asks the
 * filters, as that handler would. The first filter that takes the exception gets it through RtlUnwindEx, which runs the
 * cleanups of the frames in between and lands in the handler, as after RaiseException. A frame with another handler, a
 * filter that asks to continue, or no handler at all: RaiseException does it all as before. So it does under a debugger,
 * which only sees the exceptions that go through the kernel.
 */
typedef struct {
    ULONG count;
    struct { ULONG begin, end, handler, target; } entries[1];
} RtScopeTable;

typedef LONG (*RtFilter)(EXCEPTION_POINTERS *pointers, void *frame);

LARVA_API void larva_raise(DWORD code, DWORD flags, DWORD count, const ULONG_PTR *information) {
    if (IsDebuggerPresent()) {
        RaiseException(code, flags, count, information);
        return;
    }
    EXCEPTION_RECORD record;
    memset(&record, 0, sizeof record);
    record.ExceptionCode = code;
    record.ExceptionFlags = flags;
    record.NumberParameters = count > EXCEPTION_MAXIMUM_PARAMETERS ? EXCEPTION_MAXIMUM_PARAMETERS : count;
    for (DWORD i = 0; i < record.NumberParameters; i++)
        record.ExceptionInformation[i] = information[i];
    record.ExceptionAddress = _ReturnAddress();
    CONTEXT context, walk;
    RtlCaptureContext(&context);
    walk = context;
    for (int depth = 0; depth < 100000; depth++) {
        DWORD64 pc = walk.Rip, base = 0;
        if (!pc)
            break;
        PRUNTIME_FUNCTION entry = RtlLookupFunctionEntry(pc, &base, NULL);
        if (!entry) {
            /* A leaf function: its return address is at the top of the stack. */
            walk.Rip = *(DWORD64 *)walk.Rsp;
            walk.Rsp += 8;
            continue;
        }
        void *data = NULL;
        DWORD64 frame = 0;
        PEXCEPTION_ROUTINE handler = RtlVirtualUnwind(UNW_FLAG_EHANDLER, base, pc, entry, &walk, &data, &frame, NULL);
        if (!handler)
            continue;
        if (handler != (PEXCEPTION_ROUTINE)__C_specific_handler)
            break;
        const RtScopeTable *scopes = (const RtScopeTable *)data;
        DWORD64 offset = pc - base;
        for (ULONG s = 0; s < scopes->count; s++) {
            if (offset < scopes->entries[s].begin || offset >= scopes->entries[s].end || scopes->entries[s].target == 0)
                continue;
            LONG verdict;
            if (scopes->entries[s].handler == EXCEPTION_EXECUTE_HANDLER) {
                verdict = EXCEPTION_EXECUTE_HANDLER;
            } else {
                EXCEPTION_POINTERS pointers = { &record, &context };
                verdict = ((RtFilter)(base + scopes->entries[s].handler))(&pointers, (void *)frame);
            }
            if (verdict < 0)
                goto raise;
            if (verdict > 0)
                RtlUnwindEx((void *)frame, (void *)(base + scopes->entries[s].target), &record, (void *)(ULONG_PTR)code, &context, NULL);
        }
    }
raise:
    RaiseException(code, flags, count, information);
}

static int thread_filter(EXCEPTION_POINTERS *pointers) {
    EXCEPTION_RECORD *record = pointers->ExceptionRecord;
    if (record->ExceptionCode != LARVA_EXCEPTION || record->NumberParameters < 2)
        return EXCEPTION_CONTINUE_SEARCH;
    return EXCEPTION_EXECUTE_HANDLER;
}

static int run_thread_code(LarvaThread *me) {
    __try {
        me->code(me->env);
        return 0;
    } __except (thread_filter(GetExceptionInformation())) {
        return 1;
    }
}
#else
extern THREAD_LOCAL void *larva_exception;

static int run_thread_code(LarvaThread *me) {
    me->code(me->env);
    return larva_exception != NULL;
}
#endif

#ifdef _WIN32
static DWORD WINAPI thread_main(void *argument) {
#else
static void *thread_main(void *argument) {
#endif
    LarvaThread *me = (LarvaThread *)argument;
    this_thread = me;
#ifdef _WIN32
    ULONG_PTR low, high;
    GetCurrentThreadStackLimits(&low, &high);
    me->stack_high = (uintptr_t)high;
#else
    me->stack_high = this_stack_high();
#endif
    /* Counted as stopped until now (its record was listed by the thread that made it): it runs once no collection is on. */
    become_running(me);
    int failed = run_thread_code(me);
    /* The thread's code borrowed its environment (+0): the reference taken for it at the start ends here. */
    if (counted_program && me->env)
        larva_gc_release(me->env);
    if (failed) {
        fflush(stdout);
        fprintf(stderr, "larva: unhandled exception in thread %lld\n", (long long)me->id);
        fflush(stderr);
        larva_exit(1);
    }
    /* Done: its block closes and it leaves the list (a collection no longer waits for it or scans it). */
    int locked = rt_enter();
    close_block(&me->heap, &me->block);
    LOCK(world_lock);
    for (LarvaThread **at = &thread_list; *at; at = &(*at)->next) {
        if (*at == me) {
            *at = me->next;
            break;
        }
    }
    me->state = THREAD_DONE;
    me->env = NULL;
    me->pin_count = 0;
    RUNNING_ADD(-1);
    threads_alive--;
    me->finished = 1;
    WAKE_ALL(world_stopped);
    UNLOCK(world_lock);
    rt_leave(locked);
#ifdef _WIN32
    return 0;
#else
    return NULL;
#endif
}

/* Runs code(env) on a new thread: its handle (for thread.join). */
#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
LARVA_API int64_t larva_thread_start(void (*code)(void *), void *env) {
    if (!threading)
        threads_init();
    /* A cache line (or more) of its own: each thread writes its heap cursor on every allocation. */
    size_t record = (sizeof(LarvaThread) + 127) & ~(size_t)127;
    LarvaThread *thread = (LarvaThread *)larva_aligned_alloc(record, 128);
    if (!thread)
        fail_alloc();
    memset(thread, 0, record);
    thread->code = code;
    thread->env = env;
    thread->block = (size_t)-1;
    thread->state = THREAD_STOPPED;  /* stopped (nothing to scan yet) until it starts running */
    thread->saved_sp = thread->stack_high = 0;
    int locked = rt_enter();
    LOCK(world_lock);
    thread->id = ++next_thread_id;
    thread->next = thread_list->next;
    thread_list->next = thread;
    threads_alive++;
    leave_shared_heap(current_record());
    UNLOCK(world_lock);
    rt_leave(locked);
#ifdef _WIN32
    thread->os = CreateThread(NULL, 0, thread_main, thread, 0, NULL);
    int made = thread->os != NULL;
#else
    int made = pthread_create(&thread->os, NULL, thread_main, thread) == 0;
#endif
    if (!made) {
        /* As if it had never been: the caller says so (Thread.Start throws). */
        locked = rt_enter();
        LOCK(world_lock);
        for (LarvaThread **at = &thread_list; *at; at = &(*at)->next) {
            if (*at == thread) {
                *at = thread->next;
                break;
            }
        }
        threads_alive--;
        UNLOCK(world_lock);
        rt_leave(locked);
        larva_aligned_free(thread);
        return 0;
    }
    return (int64_t)(uintptr_t)thread;
}

/*
 * Threads of other languages (Larva.Polyglot): a library's code runs on its callers' threads. Each call in enters and
 * each return (or call out) leaves. The first thread that enters becomes the main record (threading starts with it); any
 * other gets a record of its own the first time, listed like a thread Larva started. Outside Larva code a thread counts
 * as stopped, so a collection never waits for it; with no Larva frame left on its stack (depth 0) none of its stack is
 * scanned. Code that other threads may run alongside must poll in every loop (a library built as threaded), or a
 * collection or an attach waits for a loop that never reaches a safepoint.
 */
static volatile long attach_first;  /* 1 once a thread of another language claimed the main record */

static LarvaThread *attach_thread(void) {
    if (!threading) {
        /* Threads that call in for the first time at the same time: one starts threading (and becomes the main
           record), the others wait for it to finish before they attach as threads of their own. */
#ifdef _WIN32
        if (_InterlockedCompareExchange(&attach_first, 1, 0) == 0) {
#else
        if (__sync_bool_compare_and_swap(&attach_first, 0, 1)) {
#endif
            threads_init();
            main_record.attached = 1;
            return &main_record;
        }
        while (!threading) {
#ifdef _WIN32
            SwitchToThread();
#else
            sched_yield();
#endif
        }
        FULL_FENCE();
    }
    size_t record = (sizeof(LarvaThread) + 127) & ~(size_t)127;
    LarvaThread *me = (LarvaThread *)larva_aligned_alloc(record, 128);
    if (!me)
        fail_alloc();
    memset(me, 0, record);
    me->block = (size_t)-1;
    me->state = THREAD_STOPPED;
    me->attached = 1;
#ifdef _WIN32
    ULONG_PTR low, high;
    GetCurrentThreadStackLimits(&low, &high);
    me->stack_high = (uintptr_t)high;
#else
    me->stack_high = this_stack_high();
#endif
    me->saved_sp = me->stack_high;  /* nothing of Larva's on its stack yet */
    this_thread = me;
    /* Listed with every other thread stopped, as for a collection: the only thread running so far may be allocating
       inline from the shared heap, which it gives up here (each thread allocates from a block of its own from now on). */
    LOCK(world_lock);
    while (stop_world)
        WAIT(world_resumed, world_lock);
    stop_world = 1;
    world_stopper = current_record();
    larva_poll_pending = 1;
    FULL_FENCE();
    while (running_count > 0)
        WAIT(world_stopped, world_lock);
    UNLOCK(world_lock);
    int locked = rt_enter();
    LOCK(world_lock);
    me->id = ++next_thread_id;
    me->next = thread_list->next;
    thread_list->next = me;
    threads_alive++;
    leave_shared_heap(&main_record);
    world_stopper = NULL;
    stop_world = 0;
    update_poll_pending();
    WAKE_ALL(world_resumed);
    UNLOCK(world_lock);
    rt_leave(locked);
    return me;
}

/* A collection or an attach is on: an entering thread waits for it with the lock (it counted itself; it takes that back). */
static void enter_slow(LarvaThread *me) {
    RUNNING_ADD(-1);
    LOCK(world_lock);
    WAKE_ALL(world_stopped);
    UNLOCK(world_lock);
    become_running(me);
}

/*
 * A call into Larva code from another language: the thread runs Larva code until the matching larva_runtime_leave.
 * Without a collection on it takes no lock: it counts itself running (a full barrier), then reads stop_world; a collector
 * sets stop_world, then reads running_count (fenced too), so one of them sees the other.
 */
LARVA_API void larva_runtime_enter(void) {
    LarvaThread *me = this_thread;
    if (!me)
        me = attach_thread();
    me->depth++;
    /* Stopped: outside after a return (attached), or in a call out that calls back in (any thread). */
    if (!(me->attached || me->outside > 0) || me->state != THREAD_STOPPED)
        return;
    RUNNING_ADD(1);
    if (stop_world)
        enter_slow(me);
    else
        me->state = THREAD_RUNNING;
}

/* Back to the other language (a return, or a call out): until it enters again, the thread is stopped for collections. */
LARVA_API void larva_runtime_leave(void) {
    LarvaThread *me = this_thread;
    if (!me || me->depth <= 0) {
        errors++;
        return;
    }
    me->depth--;
    if (!me->attached && me->outside == 0)
        return;
    if (me->depth == 0 && me->outside == 0) {
        /* No Larva frame left on its stack: nothing of it to scan (and no registers to save). */
        if (me->saved_sp != me->stack_high) {
            memset(me->registers, 0, sizeof me->registers);
            me->saved_sp = me->stack_high;
        }
    } else {
        SAVE_REGISTERS(me);  /* a call out: the Larva frames above stay, and are scanned from here */
    }
    me->state = THREAD_STOPPED;
    /* A full barrier (the state is seen before the count); a collector that waits for this thread is woken. */
    if (RUNNING_ADD(-1) == 1 && stop_world) {
        LOCK(world_lock);
        WAKE_ALL(world_stopped);
        UNLOCK(world_lock);
    }
}

/*
 * A call out from Larva code to another language's function (a callback), on any thread: until callin, the thread is
 * stopped for collections (its Larva frames are scanned from here), and may call into Larva again (enter and leave run it
 * and stop it again). Without threading there is nothing to do.
 */
LARVA_API void larva_runtime_callout(void) {
    LarvaThread *me = current_record();
    int level = me->outside++;
    /* The thread that stopped the world (a finalizer it runs during or right after a collection) stays as it is. */
    if (!threading || collecting > 0 || world_stopper == me || me->state == THREAD_STOPPED)
        return;
    if (level < 64)
        me->stopped_out |= (uint64_t)1 << level;
    SAVE_REGISTERS(me);
    me->state = THREAD_STOPPED;
    if (RUNNING_ADD(-1) == 1 && stop_world) {
        LOCK(world_lock);
        WAKE_ALL(world_stopped);
        UNLOCK(world_lock);
    }
}

LARVA_API void larva_runtime_callin(void) {
    LarvaThread *me = current_record();
    if (me->outside == 0)
        return;
    int level = --me->outside;
    int stopped = level < 64 && (me->stopped_out >> level & 1);
    if (level < 64)
        me->stopped_out &= ~((uint64_t)1 << level);
    /* The call out stopped the thread (and a leave inside it may have stopped it again): Larva code runs again. */
    if (!stopped || me->state != THREAD_STOPPED)
        return;
    RUNNING_ADD(1);
    if (stop_world)
        enter_slow(me);
    else
        me->state = THREAD_RUNNING;
}

/* A thread of another language that will not call in again (it ends): its record is given back. */
LARVA_API void larva_thread_detach(void) {
    LarvaThread *me = this_thread;
    if (!me || !me->attached || me->depth > 0 || me == &main_record)
        return;  /* the main record stays listed: stopped, with nothing to scan */
    if (me->state == THREAD_STOPPED)
        become_running(me);
    int locked = rt_enter();
    close_block(&me->heap, &me->block);
    LOCK(world_lock);
    for (LarvaThread **at = &thread_list; *at; at = &(*at)->next) {
        if (*at == me) {
            *at = me->next;
            break;
        }
    }
    me->state = THREAD_DONE;
    RUNNING_ADD(-1);
    threads_alive--;
    WAKE_ALL(world_stopped);
    UNLOCK(world_lock);
    rt_leave(locked);
    this_thread = NULL;
    free(me->pins);
    larva_aligned_free(me);
}

/*
 * The lock static constructors run under ($StaticInit: whichever threads make their first calls at the same time, as
 * in a library other languages call, one runs them and the others wait). The program keeps whether they ran (a runtime
 * may run several programs); the lock is the runtime's. Re-entrant for its holder (a constructor that calls an export);
 * a thread waits for it in the runtime, stopped for collections (the constructors may collect).
 */
static LarvaThread *volatile init_owner;
static int init_depth;
#ifdef _WIN32
static SRWLOCK init_lock = SRWLOCK_INIT;
#else
static pthread_mutex_t init_lock = PTHREAD_MUTEX_INITIALIZER;
#endif

LARVA_API void larva_init_lock(void) {
    LarvaThread *me = current_record();
    if (init_owner == me) {
        init_depth++;
        return;
    }
    BLOCKING_ENTER();
#ifdef _WIN32
    AcquireSRWLockExclusive(&init_lock);
#else
    pthread_mutex_lock(&init_lock);
#endif
    blocking_leave();
    init_owner = me;
    init_depth = 1;
}

LARVA_API void larva_init_unlock(void) {
    if (init_owner != current_record() || --init_depth > 0)
        return;
    init_owner = NULL;
#ifdef _WIN32
    ReleaseSRWLockExclusive(&init_lock);
#else
    pthread_mutex_unlock(&init_lock);
#endif
}

/* Waits for a thread to finish (`milliseconds`, -1: as long as it takes): 1 when it has (its handle is freed), 0 if not. */
LARVA_API int64_t larva_thread_join(int64_t handle, int64_t milliseconds) {
    LarvaThread *thread = (LarvaThread *)(uintptr_t)handle;
    if (!thread)
        return 1;
    fflush(stdout);
    BLOCKING_ENTER();
#ifdef _WIN32
    int done = WaitForSingleObject(thread->os, milliseconds < 0 ? INFINITE : (DWORD)milliseconds) == WAIT_OBJECT_0;
    if (done)
        CloseHandle(thread->os);
#else
    int done = 1;
    if (milliseconds < 0) {
        pthread_join(thread->os, NULL);
    } else {
        int64_t until = now_ns() + milliseconds * 1000000;
        while (!thread->finished && now_ns() < until) {
            struct timespec wait = { 0, 1000000 };
            nanosleep(&wait, NULL);
        }
        done = thread->finished;
        if (done)
            pthread_join(thread->os, NULL);
    }
#endif
    blocking_leave();
    if (done) {
        free(thread->pins);
        larva_aligned_free(thread);
    }
    return done;
}

/* The current thread's number: 1 for the first. */
LARVA_API int64_t larva_thread_id(void) {
    LarvaThread *me = this_thread;
    return me ? me->id : 1;
}

LARVA_API void larva_thread_yield(void) {
#ifdef _WIN32
    SwitchToThread();
#else
    sched_yield();
#endif
}

/* How many processors the program can run on. */
LARVA_API int64_t larva_cpu_count(void) {
#ifdef _WIN32
    SYSTEM_INFO info;
    GetSystemInfo(&info);
    return (int64_t)info.dwNumberOfProcessors;
#else
    long count = sysconf(_SC_NPROCESSORS_ONLN);
    return count > 0 ? count : 1;
#endif
}

#pragma optimize("", on)
/* ── Locks and conditions ─────────────────────────────────────────── */

#ifdef _WIN32
LARVA_API int64_t larva_mutex_new(void) {
    SYNC_MADE();
    SRWLOCK *lock = (SRWLOCK *)calloc(1, sizeof(SRWLOCK));
    if (!lock)
        fail_alloc();
    InitializeSRWLock(lock);
    return (int64_t)(uintptr_t)lock;
}

LARVA_API void larva_mutex_lock(int64_t handle) {
    SRWLOCK *lock = (SRWLOCK *)(uintptr_t)handle;
    if (TryAcquireSRWLockExclusive(lock))
        return;
    /* Spin a little before blocking: most holds are short. */
    for (int spin = 0; spin < 64; spin++) {
        YieldProcessor();
        if (TryAcquireSRWLockExclusive(lock))
            return;
    }
    BLOCKING_ENTER();
    AcquireSRWLockExclusive(lock);
    blocking_leave();
}

LARVA_API int64_t larva_mutex_trylock(int64_t handle) { return TryAcquireSRWLockExclusive((SRWLOCK *)(uintptr_t)handle) ? 1 : 0; }
LARVA_API void larva_mutex_unlock(int64_t handle) { ReleaseSRWLockExclusive((SRWLOCK *)(uintptr_t)handle); }
LARVA_API void larva_mutex_free(int64_t handle) {
    SYNC_FREED();
    free((void *)(uintptr_t)handle);
}

LARVA_API int64_t larva_cond_new(void) {
    SYNC_MADE();
    CONDITION_VARIABLE *condition = (CONDITION_VARIABLE *)calloc(1, sizeof(CONDITION_VARIABLE));
    if (!condition)
        fail_alloc();
    InitializeConditionVariable(condition);
    return (int64_t)(uintptr_t)condition;
}

LARVA_API int64_t larva_cond_wait(int64_t condition, int64_t lock, int64_t milliseconds) {
    BLOCKING_ENTER();
    BOOL woken = SleepConditionVariableSRW((CONDITION_VARIABLE *)(uintptr_t)condition, (SRWLOCK *)(uintptr_t)lock,
        milliseconds < 0 ? INFINITE : (DWORD)milliseconds, 0);
    blocking_leave();
    return woken ? 1 : 0;
}

LARVA_API void larva_cond_signal(int64_t condition) { WakeConditionVariable((CONDITION_VARIABLE *)(uintptr_t)condition); }
LARVA_API void larva_cond_broadcast(int64_t condition) { WakeAllConditionVariable((CONDITION_VARIABLE *)(uintptr_t)condition); }
LARVA_API void larva_cond_free(int64_t condition) {
    SYNC_FREED();
    free((void *)(uintptr_t)condition);
}
#else
LARVA_API int64_t larva_mutex_new(void) {
    SYNC_MADE();
    pthread_mutex_t *lock = (pthread_mutex_t *)calloc(1, sizeof(pthread_mutex_t));
    if (!lock)
        fail_alloc();
    pthread_mutex_init(lock, NULL);
    return (int64_t)(uintptr_t)lock;
}

LARVA_API void larva_mutex_lock(int64_t handle) {
    pthread_mutex_t *lock = (pthread_mutex_t *)(uintptr_t)handle;
    if (pthread_mutex_trylock(lock) == 0)
        return;
    BLOCKING_ENTER();
    pthread_mutex_lock(lock);
    blocking_leave();
}

LARVA_API int64_t larva_mutex_trylock(int64_t handle) { return pthread_mutex_trylock((pthread_mutex_t *)(uintptr_t)handle) == 0; }
LARVA_API void larva_mutex_unlock(int64_t handle) { pthread_mutex_unlock((pthread_mutex_t *)(uintptr_t)handle); }
LARVA_API void larva_mutex_free(int64_t handle) {
    SYNC_FREED();
    pthread_mutex_destroy((pthread_mutex_t *)(uintptr_t)handle);
    free((void *)(uintptr_t)handle);
}

LARVA_API int64_t larva_cond_new(void) {
    SYNC_MADE();
    pthread_cond_t *condition = (pthread_cond_t *)calloc(1, sizeof(pthread_cond_t));
    if (!condition)
        fail_alloc();
    pthread_cond_init(condition, NULL);
    return (int64_t)(uintptr_t)condition;
}

LARVA_API int64_t larva_cond_wait(int64_t condition, int64_t lock, int64_t milliseconds) {
    pthread_cond_t *c = (pthread_cond_t *)(uintptr_t)condition;
    pthread_mutex_t *m = (pthread_mutex_t *)(uintptr_t)lock;
    BLOCKING_ENTER();
    int result;
    if (milliseconds < 0) {
        result = pthread_cond_wait(c, m);
    } else {
        struct timespec until;
        clock_gettime(CLOCK_REALTIME, &until);
        until.tv_sec += milliseconds / 1000;
        until.tv_nsec += (milliseconds % 1000) * 1000000;
        if (until.tv_nsec >= 1000000000) {
            until.tv_sec++;
            until.tv_nsec -= 1000000000;
        }
        result = pthread_cond_timedwait(c, m, &until);
    }
    blocking_leave();
    return result == 0;
}

LARVA_API void larva_cond_signal(int64_t condition) { pthread_cond_signal((pthread_cond_t *)(uintptr_t)condition); }
LARVA_API void larva_cond_broadcast(int64_t condition) { pthread_cond_broadcast((pthread_cond_t *)(uintptr_t)condition); }
LARVA_API void larva_cond_free(int64_t condition) {
    SYNC_FREED();
    pthread_cond_destroy((pthread_cond_t *)(uintptr_t)condition);
    free((void *)(uintptr_t)condition);
}
#endif

/* ── Atomics (the x64 back end calls these; LLVM makes the instructions itself) ── */

#ifdef _WIN32
LARVA_API int64_t larva_atomic_load_i64(volatile int64_t *at) { return InterlockedCompareExchange64(at, 0, 0); }
LARVA_API void larva_atomic_store_i64(volatile int64_t *at, int64_t value) { InterlockedExchange64(at, value); }
LARVA_API int64_t larva_atomic_add_i64(volatile int64_t *at, int64_t value) { return InterlockedExchangeAdd64(at, value); }
LARVA_API int64_t larva_atomic_xchg_i64(volatile int64_t *at, int64_t value) { return InterlockedExchange64(at, value); }
LARVA_API int64_t larva_atomic_cas_i64(volatile int64_t *at, int64_t expected, int64_t value) { return InterlockedCompareExchange64(at, value, expected); }
LARVA_API int32_t larva_atomic_load_i32(volatile long *at) { return InterlockedCompareExchange(at, 0, 0); }
LARVA_API void larva_atomic_store_i32(volatile long *at, int32_t value) { InterlockedExchange(at, value); }
LARVA_API int32_t larva_atomic_add_i32(volatile long *at, int32_t value) { return InterlockedExchangeAdd(at, value); }
LARVA_API int32_t larva_atomic_xchg_i32(volatile long *at, int32_t value) { return InterlockedExchange(at, value); }
LARVA_API int32_t larva_atomic_cas_i32(volatile long *at, int32_t expected, int32_t value) { return InterlockedCompareExchange(at, value, expected); }
#else
LARVA_API int64_t larva_atomic_load_i64(int64_t *at) { return __atomic_load_n(at, __ATOMIC_SEQ_CST); }
LARVA_API void larva_atomic_store_i64(int64_t *at, int64_t value) { __atomic_store_n(at, value, __ATOMIC_SEQ_CST); }
LARVA_API int64_t larva_atomic_add_i64(int64_t *at, int64_t value) { return __atomic_fetch_add(at, value, __ATOMIC_SEQ_CST); }
LARVA_API int64_t larva_atomic_xchg_i64(int64_t *at, int64_t value) { return __atomic_exchange_n(at, value, __ATOMIC_SEQ_CST); }
LARVA_API int64_t larva_atomic_cas_i64(int64_t *at, int64_t expected, int64_t value) {
    __atomic_compare_exchange_n(at, &expected, value, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return expected;
}
LARVA_API int32_t larva_atomic_load_i32(int32_t *at) { return __atomic_load_n(at, __ATOMIC_SEQ_CST); }
LARVA_API void larva_atomic_store_i32(int32_t *at, int32_t value) { __atomic_store_n(at, value, __ATOMIC_SEQ_CST); }
LARVA_API int32_t larva_atomic_add_i32(int32_t *at, int32_t value) { return __atomic_fetch_add(at, value, __ATOMIC_SEQ_CST); }
LARVA_API int32_t larva_atomic_xchg_i32(int32_t *at, int32_t value) { return __atomic_exchange_n(at, value, __ATOMIC_SEQ_CST); }
LARVA_API int32_t larva_atomic_cas_i32(int32_t *at, int32_t expected, int32_t value) {
    __atomic_compare_exchange_n(at, &expected, value, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return expected;
}
#endif

/* Runs a command line through the system's shell (with this program's console): its exit code, or -1. */
LARVA_API int64_t larva_process_run(const int64_t *command) {
    fflush(stdout);
    fflush(stderr);
#ifdef _WIN32
    wchar_t *line = io_text(command);
    if (!line)
        return -1;
    BLOCKING_ENTER();  /* the command runs as long as it takes */
    int code = _wsystem(line);
    blocking_leave();
    free(line);
    return code;
#else
    char *line = io_text(command);
    if (!line)
        return -1;
    BLOCKING_ENTER();
    int status = system(line);
    blocking_leave();
    free(line);
    return status == -1 ? -1 : WIFEXITED(status) ? WEXITSTATUS(status) : -1;
#endif
}

/* Keeps the command line (without the program's name, UTF-8) for args.*. */
#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
static void keep_arguments(int argc, char **argv) {
    argument_count = argc > 1 ? argc - 1 : 0;
    arguments_text = (Units *)calloc((size_t)argument_count + 1, sizeof(Units));
    for (int64_t i = 0; i < argument_count; i++)
        units_utf8(&arguments_text[i], (const unsigned char *)argv[i + 1], strlen(argv[i + 1]));
}

#pragma optimize("", on)
/* ── Soft-float routines (Windows) ───────────────────────────────── */

#ifdef _WIN32
/*
 * What LLVM calls for f16 and f128 on x86-64 (compiler-rt's names and contracts); MSVC's libraries do not have them, and
 * POSIX toolchains link libgcc or compiler-rt. A half travels in the low 16 bits of an XMM register, an f128 by reference.
 */
static float half_to_float(uint16_t h) {
    uint32_t sign = (uint32_t)(h & 0x8000) << 16, exponent = (h >> 10) & 0x1F, mantissa = h & 0x3FF, bits;
    if (exponent == 0) {
        if (mantissa == 0) {
            bits = sign;
        } else {
            /* Subnormal: normalize it. */
            exponent = 127 - 15 + 1;
            while (!(mantissa & 0x400)) {
                mantissa <<= 1;
                exponent--;
            }
            bits = sign | exponent << 23 | (mantissa & 0x3FF) << 13;
        }
    } else if (exponent == 31) {
        bits = sign | 0x7F800000 | mantissa << 13;
    } else {
        bits = sign | (exponent + 112) << 23 | mantissa << 13;
    }
    float value;
    memcpy(&value, &bits, sizeof value);
    return value;
}

/* Rounds to nearest, ties to even. */
static uint16_t float_to_half(float value) {
    uint32_t x;
    memcpy(&x, &value, sizeof x);
    uint32_t sign = (x >> 16) & 0x8000, mantissa = x & 0x7FFFFF;
    int32_t biased = (int32_t)((x >> 23) & 0xFF);
    if (biased == 0xFF)
        return (uint16_t)(sign | 0x7C00 | (mantissa ? 0x200 : 0));
    int32_t exponent = biased - 127 + 15;
    if (exponent >= 31)
        return (uint16_t)(sign | 0x7C00);
    if (exponent <= 0) {
        if (exponent < -10)
            return (uint16_t)sign;
        mantissa |= 0x800000;
        uint32_t shift = (uint32_t)(14 - exponent), half = mantissa >> shift, rest = mantissa & ((1u << shift) - 1), middle = 1u << (shift - 1);
        if (rest > middle || (rest == middle && (half & 1)))
            half++;
        return (uint16_t)(sign | half);
    }
    uint32_t half = sign | (uint32_t)exponent << 10 | mantissa >> 13, rest = mantissa & 0x1FFF;
    if (rest > 0x1000 || (rest == 0x1000 && (half & 1)))
        half++;
    return (uint16_t)half;
}

static uint16_t half_in(float reg) {
    uint32_t bits;
    memcpy(&bits, &reg, sizeof bits);
    return (uint16_t)bits;
}

static float half_out(uint16_t half) {
    uint32_t bits = half;
    float reg;
    memcpy(&reg, &bits, sizeof reg);
    return reg;
}

LARVA_API float __extendhfsf2(float reg) { return half_to_float(half_in(reg)); }
LARVA_API double __extendhfdf2(float reg) { return half_to_float(half_in(reg)); }
LARVA_API float __truncsfhf2(float value) { return half_out(float_to_half(value)); }
LARVA_API float __truncdfhf2(double value) { return half_out(float_to_half((float)value)); }

/* An f128 as two 64-bit halves, low first. */
static int quad_nan(const uint64_t *q) {
    uint64_t high = q[1] & 0x7FFFFFFFFFFFFFFFull;
    return high > 0x7FFF000000000000ull || (high == 0x7FFF000000000000ull && q[0] != 0);
}

static int quad_compare(const uint64_t *a, const uint64_t *b, int unordered) {
    if (quad_nan(a) || quad_nan(b))
        return unordered;
    uint64_t magnitude_a = a[1] & 0x7FFFFFFFFFFFFFFFull, magnitude_b = b[1] & 0x7FFFFFFFFFFFFFFFull;
    if (magnitude_a == 0 && a[0] == 0 && magnitude_b == 0 && b[0] == 0)
        return 0; /* +0 == -0 */
    int negative_a = (int)(a[1] >> 63), negative_b = (int)(b[1] >> 63);
    if (negative_a != negative_b)
        return negative_a ? -1 : 1;
    int by_magnitude = magnitude_a != magnitude_b ? (magnitude_a < magnitude_b ? -1 : 1) : a[0] != b[0] ? (a[0] < b[0] ? -1 : 1) : 0;
    return negative_a ? -by_magnitude : by_magnitude;
}

/* `<`, `<=`, `==`, `!=` are false (1) on unordered values; `>`, `>=` are false (-1). */
LARVA_API int __eqtf2(const uint64_t *a, const uint64_t *b) { return quad_compare(a, b, 1); }
LARVA_API int __netf2(const uint64_t *a, const uint64_t *b) { return quad_compare(a, b, 1); }
LARVA_API int __lttf2(const uint64_t *a, const uint64_t *b) { return quad_compare(a, b, 1); }
LARVA_API int __letf2(const uint64_t *a, const uint64_t *b) { return quad_compare(a, b, 1); }
LARVA_API int __cmptf2(const uint64_t *a, const uint64_t *b) { return quad_compare(a, b, 1); }
LARVA_API int __gttf2(const uint64_t *a, const uint64_t *b) { return quad_compare(a, b, -1); }
LARVA_API int __getf2(const uint64_t *a, const uint64_t *b) { return quad_compare(a, b, -1); }
LARVA_API int __unordtf2(const uint64_t *a, const uint64_t *b) { return quad_nan(a) || quad_nan(b); }

/* 128-bit integers <-> f64 (compiler-rt's names): the integer argument travels by reference, a 128-bit result comes
   back in XMM0. Rounded to nearest, ties to even, as a conversion instruction would. */
static double u128_to_double(uint64_t low, uint64_t high) {
    if (high == 0)
        return (double)low; /* MSVC's u64 -> f64 rounds correctly */
    unsigned long top_bit;
    _BitScanReverse64(&top_bit, high);
    int length = 64 + (int)top_bit + 1; /* 65 ... 128 */
    int shift = length - 64;            /* 1 ... 64 */
    uint64_t top = shift == 64 ? high : (high << (64 - shift)) | (low >> shift);
    uint64_t lost = shift == 64 ? low : low & ((1ull << shift) - 1);
    if (lost)
        top |= 1; /* sticky: below the 53 bits an f64 keeps, so it only breaks ties */
    uint64_t scale_bits = (uint64_t)(1023 + shift) << 52;
    double scale;
    memcpy(&scale, &scale_bits, sizeof scale);
    return (double)top * scale;
}

LARVA_API double __floatuntidf(const uint64_t *x) { return u128_to_double(x[0], x[1]); }

LARVA_API double __floattidf(const uint64_t *x) {
    if (!(x[1] >> 63))
        return u128_to_double(x[0], x[1]);
    uint64_t low = ~x[0] + 1, high = ~x[1] + (low == 0);
    return -u128_to_double(low, high);
}

/* |x| truncated toward zero, as 128 bits (x below 2^128). */
static void double_to_u128(double x, uint64_t *low, uint64_t *high) {
    if (x < 18446744073709551616.0) {
        *low = x < 9223372036854775808.0 ? (uint64_t)(int64_t)x : (uint64_t)(int64_t)(x - 9223372036854775808.0) + 0x8000000000000000ull;
        *high = 0;
        return;
    }
    uint64_t bits;
    memcpy(&bits, &x, sizeof bits);
    int exponent = (int)((bits >> 52) & 0x7FF) - 1075; /* 12 ... */
    uint64_t mantissa = (bits & 0xFFFFFFFFFFFFFull) | 0x10000000000000ull;
    if (exponent >= 76) { /* beyond 128 bits */
        *low = ~0ull;
        *high = ~0ull;
        return;
    }
    *low = exponent >= 64 ? 0 : mantissa << exponent;
    *high = exponent >= 64 ? mantissa << (exponent - 64) : mantissa >> (64 - exponent);
}

LARVA_API __m128i __fixunsdfti(double x) {
    uint64_t low = 0, high = 0;
    if (x > 0)
        double_to_u128(x, &low, &high);
    return _mm_set_epi64x((int64_t)high, (int64_t)low);
}

LARVA_API __m128i __fixdfti(double x) {
    uint64_t low = 0, high = 0;
    double_to_u128(x < 0 ? -x : x, &low, &high);
    if (x < 0) {
        low = ~low + 1;
        high = ~high + (low == 0);
    }
    return _mm_set_epi64x((int64_t)high, (int64_t)low);
}
#endif

/* ── Panics ──────────────────────────────────────────────────────── */

/* ── Wide integers (128 and 256 bits) for the direct x86-64 back end: 64-bit limbs, lowest first ── */

LARVA_API void larva_panic(int32_t code, int64_t a, int64_t b);

static int wide_is_negative(const uint64_t *x, int limbs) { return (x[limbs - 1] >> 63) != 0; }

static void wide_negate(uint64_t *x, int limbs) {
    uint64_t carry = 1;
    for (int i = 0; i < limbs; i++) {
        uint64_t v = ~x[i] + carry;
        carry = (carry && v == 0) ? 1 : 0;
        x[i] = v;
    }
}

static int wide_ucompare(const uint64_t *a, const uint64_t *b, int limbs) {
    for (int i = limbs - 1; i >= 0; i--) {
        if (a[i] != b[i])
            return a[i] < b[i] ? -1 : 1;
    }
    return 0;
}

static void wide_usub(uint64_t *a, const uint64_t *b, int limbs) {
    uint64_t borrow = 0;
    for (int i = 0; i < limbs; i++) {
        uint64_t d = a[i] - b[i] - borrow;
        borrow = (a[i] < b[i] || (a[i] == b[i] && borrow)) ? 1 : 0;
        a[i] = d;
    }
}

static void wide_shl1(uint64_t *x, int limbs) {
    for (int i = limbs - 1; i > 0; i--)
        x[i] = (x[i] << 1) | (x[i - 1] >> 63);
    x[0] <<= 1;
}

static int wide_is_zero(const uint64_t *x, int limbs) {
    for (int i = 0; i < limbs; i++)
        if (x[i]) return 0;
    return 1;
}

/* Shift-subtract long division of unsigned limbs: q = a / b, r = a % b (either may be null). */
static void wide_udivrem(const uint64_t *a, const uint64_t *b, uint64_t *q, uint64_t *r, int limbs) {
    uint64_t rem[4] = {0, 0, 0, 0};
    uint64_t quo[4] = {0, 0, 0, 0};
    for (int bit = 64 * limbs - 1; bit >= 0; bit--) {
        wide_shl1(rem, limbs);
        rem[0] |= (a[bit / 64] >> (bit % 64)) & 1;
        if (wide_ucompare(rem, b, limbs) >= 0) {
            wide_usub(rem, b, limbs);
            quo[bit / 64] |= (uint64_t)1 << (bit % 64);
        }
    }
    if (q) memcpy(q, quo, 8 * limbs);
    if (r) memcpy(r, rem, 8 * limbs);
}

static void wide_divide(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs, int is_signed, int remainder) {
    if (wide_is_zero(b, limbs)) {
        larva_panic(2, 0, 0);
        return;
    }
    uint64_t na[4], nb[4];
    memcpy(na, a, 8 * limbs);
    memcpy(nb, b, 8 * limbs);
    int negate_a = is_signed && wide_is_negative(na, limbs);
    int negate_b = is_signed && wide_is_negative(nb, limbs);
    if (negate_a) wide_negate(na, limbs);
    if (negate_b) wide_negate(nb, limbs);
    if (remainder) {
        wide_udivrem(na, nb, NULL, result, limbs);
        if (negate_a) wide_negate(result, limbs); /* the remainder takes the dividend's sign */
    } else {
        wide_udivrem(na, nb, result, NULL, limbs);
        if (negate_a != negate_b) wide_negate(result, limbs);
    }
}

LARVA_API void larva_wide_udiv(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) { wide_divide(a, b, result, limbs, 0, 0); }
LARVA_API void larva_wide_urem(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) { wide_divide(a, b, result, limbs, 0, 1); }
LARVA_API void larva_wide_sdiv(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) { wide_divide(a, b, result, limbs, 1, 0); }
LARVA_API void larva_wide_srem(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) { wide_divide(a, b, result, limbs, 1, 1); }

/* The shift amount is the low limb of b, masked to the width (as x86 masks its shifts). */
LARVA_API void larva_wide_shl(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) {
    int amount = (int)(b[0] & (uint64_t)(64 * limbs - 1));
    int whole = amount / 64, part = amount % 64;
    for (int i = limbs - 1; i >= 0; i--) {
        uint64_t v = 0;
        if (i - whole >= 0) {
            v = a[i - whole] << part;
            if (part && i - whole - 1 >= 0)
                v |= a[i - whole - 1] >> (64 - part);
        }
        result[i] = v;
    }
}

static void wide_shr(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs, uint64_t fill) {
    int amount = (int)(b[0] & (uint64_t)(64 * limbs - 1));
    int whole = amount / 64, part = amount % 64;
    for (int i = 0; i < limbs; i++) {
        uint64_t v;
        if (i + whole < limbs) {
            v = a[i + whole] >> part;
            if (part)
                v |= (i + whole + 1 < limbs ? a[i + whole + 1] : fill) << (64 - part);
        } else {
            v = fill;
        }
        result[i] = v;
    }
}

LARVA_API void larva_wide_lshr(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) { wide_shr(a, b, result, limbs, 0); }
LARVA_API void larva_wide_ashr(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) {
    wide_shr(a, b, result, limbs, wide_is_negative(a, limbs) ? ~(uint64_t)0 : 0);
}

/* ── Software floats for the direct x86-64 back end: f128 and f256 arithmetic and comparisons, and conversions between
 * any float and any integer or float width (what Larva.Native.NativeRuntime computes for the JIT and the VM computes with
 * SoftFloat, in C#: the same results, bit for bit). Values are 64-bit limbs, lowest first; a narrower float or integer
 * sits in the low bytes of an 8-byte slot (integers in their canonical 64-bit form, extended by signedness). Every result
 * is rounded to nearest, ties to even; NaNs come out as the canonical quiet NaN. ── */

#define FL_WORDS 13 /* 832 bits of working precision: an f256 division needs 3·236 + 5 */

typedef struct { int bits, exponent_bits, fraction_bits, bias, limbs; } fl_format;

static fl_format fl_format_of(int bits) {
    fl_format f;
    f.bits = bits;
    f.exponent_bits = bits == 16 ? 5 : bits == 32 ? 8 : bits == 64 ? 11 : bits == 128 ? 15 : 19;
    f.fraction_bits = bits - 1 - f.exponent_bits;
    f.bias = (1 << (f.exponent_bits - 1)) - 1;
    f.limbs = bits < 64 ? 1 : bits / 64;
    return f;
}

typedef struct { uint64_t w[FL_WORDS]; } fl_big;

static void fl_clear(fl_big *x) {
    int i;
    for (i = 0; i < FL_WORDS; i++) x->w[i] = 0;
}

static int fl_is_zero(const fl_big *x) {
    int i;
    for (i = 0; i < FL_WORDS; i++) if (x->w[i]) return 0;
    return 1;
}

/* The index of the highest set bit; -1 for zero. */
static int fl_msb(const fl_big *x) {
    int i, b;
    for (i = FL_WORDS - 1; i >= 0; i--) {
        if (x->w[i]) {
            for (b = 63; !((x->w[i] >> b) & 1); b--) {}
            return 64 * i + b;
        }
    }
    return -1;
}

static int fl_bit(const fl_big *x, int i) { return i < 0 || i >= 64 * FL_WORDS ? 0 : (int)((x->w[i / 64] >> (i % 64)) & 1); }
static void fl_set_bit(fl_big *x, int i) { x->w[i / 64] |= (uint64_t)1 << (i % 64); }
static void fl_clear_bit(fl_big *x, int i) { x->w[i / 64] &= ~((uint64_t)1 << (i % 64)); }

static void fl_shl(fl_big *x, int n) {
    int words, bits, i;
    if (n <= 0) return;
    if (n >= 64 * FL_WORDS) { fl_clear(x); return; }
    words = n / 64; bits = n % 64;
    for (i = FL_WORDS - 1; i >= 0; i--) {
        uint64_t v = i - words >= 0 ? x->w[i - words] << bits : 0;
        if (bits && i - words - 1 >= 0) v |= x->w[i - words - 1] >> (64 - bits);
        x->w[i] = v;
    }
}

/* Shifts right; says whether a set bit was shifted out (the sticky bit). */
static int fl_shr(fl_big *x, int n) {
    int words, bits, i, sticky = 0;
    if (n <= 0) return 0;
    if (n >= 64 * FL_WORDS) { sticky = !fl_is_zero(x); fl_clear(x); return sticky; }
    words = n / 64; bits = n % 64;
    for (i = 0; i < words; i++) if (x->w[i]) sticky = 1;
    if (bits && (x->w[words] & (((uint64_t)1 << bits) - 1))) sticky = 1;
    for (i = 0; i < FL_WORDS; i++) {
        uint64_t v = i + words < FL_WORDS ? x->w[i + words] >> bits : 0;
        if (bits && i + words + 1 < FL_WORDS) v |= x->w[i + words + 1] << (64 - bits);
        x->w[i] = v;
    }
    return sticky;
}

static int fl_cmp(const fl_big *a, const fl_big *b) {
    int i;
    for (i = FL_WORDS - 1; i >= 0; i--) if (a->w[i] != b->w[i]) return a->w[i] < b->w[i] ? -1 : 1;
    return 0;
}

static void fl_add(fl_big *r, const fl_big *a, const fl_big *b) {
    uint64_t carry = 0;
    int i;
    for (i = 0; i < FL_WORDS; i++) {
        uint64_t s = a->w[i] + b->w[i], c = s < a->w[i], t = s + carry;
        c |= t < s;
        r->w[i] = t;
        carry = c;
    }
}

/* a - b for a >= b. */
static void fl_sub(fl_big *r, const fl_big *a, const fl_big *b) {
    uint64_t borrow = 0;
    int i;
    for (i = 0; i < FL_WORDS; i++) {
        uint64_t d = a->w[i] - b->w[i], bo = a->w[i] < b->w[i], t = d - borrow;
        bo |= d < borrow;
        r->w[i] = t;
        borrow = bo;
    }
}

static void fl_add_one(fl_big *x) {
    int i;
    for (i = 0; i < FL_WORDS; i++) if (++x->w[i]) return;
}

static void fl_sub_one(fl_big *x) {
    int i;
    for (i = 0; i < FL_WORDS; i++) if (x->w[i]--) return;
}

static void fl_mul64(uint64_t a, uint64_t b, uint64_t *lo, uint64_t *hi) {
    uint64_t a0 = (uint32_t)a, a1 = a >> 32, b0 = (uint32_t)b, b1 = b >> 32;
    uint64_t p00 = a0 * b0, p01 = a0 * b1, p10 = a1 * b0, p11 = a1 * b1;
    uint64_t mid = (p00 >> 32) + (uint32_t)p01 + (uint32_t)p10;
    *lo = (mid << 32) | (uint32_t)p00;
    *hi = p11 + (p01 >> 32) + (p10 >> 32) + (mid >> 32);
}

/* r = a × b (r apart from a and b); what passes the top word is lost (the callers keep their products inside it). */
static void fl_mul(fl_big *r, const fl_big *a, const fl_big *b) {
    int i, j, k;
    fl_clear(r);
    for (i = 0; i < FL_WORDS; i++) {
        if (!a->w[i]) continue;
        for (j = 0; i + j < FL_WORDS; j++) {
            uint64_t lo, hi, carry;
            if (!b->w[j]) continue;
            fl_mul64(a->w[i], b->w[j], &lo, &hi);
            carry = (r->w[i + j] += lo) < lo;
            for (k = i + j + 1; k < FL_WORDS && (hi || carry); k++) {
                uint64_t before = r->w[k];
                r->w[k] += hi + carry;
                carry = r->w[k] < before || (hi + carry < hi);
                hi = 0;
            }
        }
    }
}

/* q = a / b, r = a % b (b nonzero), bit by bit. */
static void fl_divrem(fl_big *q, fl_big *r, const fl_big *a, const fl_big *b) {
    int i;
    fl_clear(q);
    fl_clear(r);
    for (i = fl_msb(a); i >= 0; i--) {
        fl_shl(r, 1);
        r->w[0] |= (uint64_t)fl_bit(a, i);
        if (fl_cmp(r, b) >= 0) {
            fl_sub(r, r, b);
            fl_set_bit(q, i);
        }
    }
}

/* A number taken apart: sig × 2^exponent for a finite one (the significand holds the hidden bit). */
typedef struct { int negative, cls, exponent; fl_big sig; } fl_value; /* cls: 0 zero, 1 finite, 2 infinity, 3 NaN */

static void fl_unpack(fl_value *v, const uint64_t *bits, fl_format f) {
    int i, e = 0, word = f.fraction_bits / 64, bit = f.fraction_bits % 64;
    fl_big raw;
    fl_clear(&raw);
    for (i = 0; i < f.limbs; i++) raw.w[i] = bits[i];
    if (f.bits < 64) raw.w[0] &= ((uint64_t)1 << f.bits) - 1;
    v->negative = fl_bit(&raw, f.bits - 1);
    for (i = 0; i < f.exponent_bits; i++) e |= fl_bit(&raw, f.fraction_bits + i) << i;
    v->sig = raw;
    v->sig.w[word] &= bit ? ((uint64_t)1 << bit) - 1 : 0;
    for (i = word + 1; i < FL_WORDS; i++) v->sig.w[i] = 0;
    v->exponent = 0;
    if (e == (1 << f.exponent_bits) - 1) { v->cls = fl_is_zero(&v->sig) ? 2 : 3; return; }
    if (e == 0) {
        if (fl_is_zero(&v->sig)) { v->cls = 0; return; }
        v->cls = 1;
        v->exponent = 1 - f.bias - f.fraction_bits;
        return;
    }
    fl_set_bit(&v->sig, f.fraction_bits);
    v->cls = 1;
    v->exponent = e - f.bias - f.fraction_bits;
}

static void fl_out(uint64_t *out, fl_format f, const fl_big *x) {
    int i;
    for (i = 0; i < f.limbs; i++) out[i] = x->w[i];
}

/* A zero (cls 0), an infinity (2) or the canonical quiet NaN (3). */
static void fl_special(uint64_t *out, fl_format f, int negative, int cls) {
    fl_big x;
    int i;
    fl_clear(&x);
    if (cls == 2 || cls == 3) for (i = 0; i < f.exponent_bits; i++) fl_set_bit(&x, f.fraction_bits + i);
    if (cls == 3) fl_set_bit(&x, f.fraction_bits - 1);
    if (negative && cls != 3) fl_set_bit(&x, f.bits - 1);
    fl_out(out, f, &x);
}

/* mag × 2^exponent rounded to nearest even into the format (sticky: nonzero bits below mag's lowest one), with overflow
 * to infinity and gradual underflow. */
static void fl_pack(uint64_t *out, fl_format f, int negative, fl_big *mag, int exponent, int sticky) {
    int msb = fl_msb(mag), e, shift, i, field;
    if (msb < 0) { fl_special(out, f, negative, 0); return; }
    e = exponent + msb;
    shift = msb - f.fraction_bits;
    if (e < 1 - f.bias) { shift += (1 - f.bias) - e; e = 1 - f.bias; }
    if (shift <= 0) {
        fl_shl(mag, -shift);
    } else {
        int below = fl_shr(mag, shift - 1) | sticky;
        int round = (int)(mag->w[0] & 1);
        fl_shr(mag, 1);
        if (round && (below || (mag->w[0] & 1))) {
            fl_add_one(mag);
            if (fl_bit(mag, f.fraction_bits + 1)) { fl_shr(mag, 1); e++; }
        }
    }
    if (e > f.bias) { fl_special(out, f, negative, 2); return; }
    if (fl_bit(mag, f.fraction_bits)) {
        fl_clear_bit(mag, f.fraction_bits);
        field = e + f.bias;
        for (i = 0; i < f.exponent_bits; i++) if ((field >> i) & 1) fl_set_bit(mag, f.fraction_bits + i);
    }
    if (negative) fl_set_bit(mag, f.bits - 1);
    fl_out(out, f, mag);
}

static void fl_repack(uint64_t *out, fl_format f, fl_value *x) {
    if (x->cls != 1) fl_special(out, f, x->negative, x->cls);
    else fl_pack(out, f, x->negative, &x->sig, x->exponent, 0);
}

static void fl_add_values(uint64_t *out, fl_format f, fl_value *x, fl_value *y) {
    fl_big sx, sy, r;
    int d, sticky, exponent;
    if (x->cls == 3 || y->cls == 3) { fl_special(out, f, 0, 3); return; }
    if (x->cls == 2) {
        if (y->cls == 2 && x->negative != y->negative) fl_special(out, f, 0, 3);
        else fl_special(out, f, x->negative, 2);
        return;
    }
    if (y->cls == 2) { fl_special(out, f, y->negative, 2); return; }
    if (x->cls == 0) {
        if (y->cls == 0) fl_special(out, f, x->negative && y->negative, 0);
        else fl_repack(out, f, y);
        return;
    }
    if (y->cls == 0) { fl_repack(out, f, x); return; }
    if (x->exponent < y->exponent) { fl_value *t = x; x = y; y = t; }
    /* Guard bits below both, so the smaller one's dropped bits only reach the result as a sticky bit. */
    sx = x->sig; sy = y->sig;
    fl_shl(&sx, 64);
    fl_shl(&sy, 64);
    d = x->exponent - y->exponent;
    sticky = fl_shr(&sy, d);
    exponent = x->exponent - 64;
    if (x->negative == y->negative) {
        fl_add(&r, &sx, &sy);
        fl_pack(out, f, x->negative, &r, exponent, sticky);
        return;
    }
    if (fl_cmp(&sx, &sy) >= 0) {
        /* The dropped bits of the smaller one make the difference a little less than sx - sy. */
        fl_sub(&r, &sx, &sy);
        if (sticky) fl_sub_one(&r);
        if (fl_is_zero(&r) && !sticky) fl_special(out, f, 0, 0);
        else fl_pack(out, f, x->negative, &r, exponent, sticky);
        return;
    }
    fl_sub(&r, &sy, &sx);
    fl_pack(out, f, y->negative, &r, exponent, sticky);
}

static void fl_mul_values(uint64_t *out, fl_format f, fl_value *x, fl_value *y) {
    fl_big r;
    int negative = x->negative != y->negative;
    if (x->cls == 3 || y->cls == 3) { fl_special(out, f, 0, 3); return; }
    if (x->cls == 2 || y->cls == 2) { fl_special(out, f, negative, x->cls == 0 || y->cls == 0 ? 3 : 2); return; }
    if (x->cls == 0 || y->cls == 0) { fl_special(out, f, negative, 0); return; }
    fl_mul(&r, &x->sig, &y->sig);
    fl_pack(out, f, negative, &r, x->exponent + y->exponent, 0);
}

static void fl_div_values(uint64_t *out, fl_format f, fl_value *x, fl_value *y) {
    fl_big num, q, r;
    int negative = x->negative != y->negative, extra = 2 * f.fraction_bits + 4;
    if (x->cls == 3 || y->cls == 3) { fl_special(out, f, 0, 3); return; }
    if (x->cls == 2) { fl_special(out, f, negative, y->cls == 2 ? 3 : 2); return; }
    if (y->cls == 2) { fl_special(out, f, negative, 0); return; }
    if (y->cls == 0) { fl_special(out, f, negative, x->cls == 0 ? 3 : 2); return; }
    if (x->cls == 0) { fl_special(out, f, negative, 0); return; }
    /* Enough quotient bits whatever the significands' widths (a subnormal's may be tiny): the rest is sticky. */
    num = x->sig;
    fl_shl(&num, extra);
    fl_divrem(&q, &r, &num, &y->sig);
    fl_pack(out, f, negative, &q, x->exponent - y->exponent - extra, !fl_is_zero(&r));
}

/* The remainder of a truncating division (fmod): exact, with the sign of the dividend. */
static void fl_rem_values(uint64_t *out, fl_format f, fl_value *x, fl_value *y) {
    fl_big q, r, b;
    int e;
    if (x->cls == 3 || y->cls == 3 || x->cls == 2 || y->cls == 0) { fl_special(out, f, 0, 3); return; }
    if (y->cls == 2 || x->cls == 0) { fl_repack(out, f, x); return; }
    b = y->sig;
    if (x->exponent >= y->exponent) {
        int n = x->exponent - y->exponent;
        fl_divrem(&q, &r, &x->sig, &b);
        while (n-- > 0) {
            fl_shl(&r, 1);
            if (fl_cmp(&r, &b) >= 0) fl_sub(&r, &r, &b);
        }
        e = y->exponent;
    } else {
        int d = y->exponent - x->exponent;
        if (d > f.fraction_bits + 2) { fl_repack(out, f, x); return; } /* |x| < |y| */
        fl_shl(&b, d);
        fl_divrem(&q, &r, &x->sig, &b);
        e = x->exponent;
    }
    if (fl_is_zero(&r)) fl_special(out, f, x->negative, 0);
    else fl_pack(out, f, x->negative, &r, e, 0);
}

/* -1, 0 or 1 by magnitude (finite or infinite values). */
static int fl_compare_magnitudes(const fl_value *x, const fl_value *y) {
    fl_big sx, sy;
    int ex, ey;
    if (x->cls == 2 || y->cls == 2) return x->cls == y->cls ? 0 : x->cls == 2 ? 1 : -1;
    ex = x->exponent + fl_msb(&x->sig) + 1;
    ey = y->exponent + fl_msb(&y->sig) + 1;
    if (ex != ey) return ex < ey ? -1 : 1;
    sx = x->sig; sy = y->sig;
    if (x->exponent > y->exponent) fl_shl(&sx, x->exponent - y->exponent);
    else fl_shl(&sy, y->exponent - x->exponent);
    return fl_cmp(&sx, &sy);
}

/* -1, 0 or 1; 2 when unordered (a NaN). +0 and -0 are equal. */
static int fl_compare(const fl_value *x, const fl_value *y) {
    int by_magnitude;
    if (x->cls == 3 || y->cls == 3) return 2;
    if (x->cls == 0 && y->cls == 0) return 0;
    if (x->cls == 0) return y->negative ? 1 : -1;
    if (y->cls == 0) return x->negative ? -1 : 1;
    if (x->negative != y->negative) return x->negative ? -1 : 1;
    by_magnitude = fl_compare_magnitudes(x, y);
    return x->negative ? -by_magnitude : by_magnitude;
}

LARVA_API void larva_float_add(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) {
    fl_format f = fl_format_of(64 * limbs);
    fl_value x, y;
    fl_unpack(&x, a, f);
    fl_unpack(&y, b, f);
    fl_add_values(result, f, &x, &y);
}

LARVA_API void larva_float_mul(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) {
    fl_format f = fl_format_of(64 * limbs);
    fl_value x, y;
    fl_unpack(&x, a, f);
    fl_unpack(&y, b, f);
    fl_mul_values(result, f, &x, &y);
}

LARVA_API void larva_float_div(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) {
    fl_format f = fl_format_of(64 * limbs);
    fl_value x, y;
    fl_unpack(&x, a, f);
    fl_unpack(&y, b, f);
    fl_div_values(result, f, &x, &y);
}

LARVA_API void larva_float_rem(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) {
    fl_format f = fl_format_of(64 * limbs);
    fl_value x, y;
    fl_unpack(&x, a, f);
    fl_unpack(&y, b, f);
    fl_rem_values(result, f, &x, &y);
}

LARVA_API void larva_float_sub(const uint64_t *a, const uint64_t *b, uint64_t *result, int limbs) {
    fl_format f = fl_format_of(64 * limbs);
    fl_value x, y;
    fl_unpack(&x, a, f);
    fl_unpack(&y, b, f);
    y.negative = !y.negative;
    fl_add_values(result, f, &x, &y);
}

/* 1 when the condition (0 ==, 1 !=, 2 <, 3 <=, 4 >, 5 >=) holds; a NaN makes every one false but !=. */
LARVA_API int32_t larva_float_cmp(const uint64_t *a, const uint64_t *b, int limbs, int condition) {
    fl_format f = fl_format_of(64 * limbs);
    fl_value x, y;
    int order;
    fl_unpack(&x, a, f);
    fl_unpack(&y, b, f);
    order = fl_compare(&x, &y);
    switch (condition) {
    case 0: return order == 0;
    case 1: return order != 0;
    case 2: return order == -1;
    case 3: return order == -1 || order == 0;
    case 4: return order == 1;
    default: return order == 1 || order == 0;
    }
}

/* Converts the value at `src` (type `from`) into `dst` (type `to`): a type is its width (12 bits), with 0x1000 for
 * signed and 0x2000 for float. A float to an integer truncates and wraps to the width (NaN and the infinities give 0). */
LARVA_API void larva_float_conv(const uint64_t *src, uint64_t *dst, int from, int to) {
    int from_bits = from & 0xFFF, to_bits = to & 0xFFF;
    int from_float = (from & 0x2000) != 0, to_float = (to & 0x2000) != 0;
    int from_signed = (from & 0x1000) != 0, to_signed = (to & 0x1000) != 0;
    int from_limbs = from_bits < 64 ? 1 : from_bits / 64, to_limbs = to_bits < 64 ? 1 : to_bits / 64;
    fl_big mag;
    int negative = 0, i;
    fl_clear(&mag);
    if (from_float) {
        fl_value v;
        fl_unpack(&v, src, fl_format_of(from_bits));
        if (to_float) { fl_repack(dst, fl_format_of(to_bits), &v); return; }
        /* Saturating, as every float to integer conversion of Larva: out of the integer's range gives its nearest
           limit, NaN gives 0. `limit` is the bits of magnitude the integer holds (one less for a signed one). */
        {
            int limit = to_signed ? to_bits - 1 : to_bits, over = v.cls == 2;
            negative = v.cls == 1 || v.cls == 2 ? v.negative : 0;
            if (v.cls == 1) {
                mag = v.sig;
                if (v.exponent >= 0) {
                    if (fl_msb(&mag) + v.exponent >= limit) over = 1;
                    else fl_shl(&mag, v.exponent);
                } else {
                    fl_shr(&mag, -v.exponent);
                    if (fl_msb(&mag) >= limit) over = 1;
                }
            }
            if (negative && !to_signed) { fl_clear(&mag); over = 0; }
            if (over) {
                /* The largest magnitude: 2^limit - 1, or 2^limit for the least value of a signed integer. */
                fl_clear(&mag);
                if (negative) mag.w[limit / 64] = (uint64_t)1 << (limit % 64);
                else for (i = 0; i < limit; i++) mag.w[i / 64] |= (uint64_t)1 << (i % 64);
            }
        }
        /* Wrapped to the width, in two's complement; then the canonical form of a narrow integer. */
        for (i = to_limbs; i < FL_WORDS; i++) mag.w[i] = 0;
        if (to_bits < 64) mag.w[0] &= ((uint64_t)1 << to_bits) - 1;
        if (negative && !fl_is_zero(&mag)) {
            for (i = 0; i < to_limbs; i++) mag.w[i] = ~mag.w[i];
            for (i = 0; i < to_limbs; i++) if (++mag.w[i]) break;
            if (to_bits < 64) mag.w[0] &= ((uint64_t)1 << to_bits) - 1;
        }
        if (to_bits < 64 && to_signed && ((mag.w[0] >> (to_bits - 1)) & 1)) mag.w[0] |= ~(uint64_t)0 << to_bits;
        for (i = 0; i < to_limbs; i++) dst[i] = mag.w[i];
        return;
    }
    for (i = 0; i < from_limbs; i++) mag.w[i] = src[i];
    if (from_bits < 64) {
        uint64_t mask = ((uint64_t)1 << from_bits) - 1;
        if (from_signed && ((mag.w[0] >> (from_bits - 1)) & 1)) mag.w[0] |= ~mask;
        else mag.w[0] &= mask;
    }
    if (from_signed && (mag.w[from_limbs - 1] >> 63)) {
        negative = 1;
        for (i = 0; i < from_limbs; i++) mag.w[i] = ~mag.w[i];
        for (i = 0; i < from_limbs; i++) if (++mag.w[i]) break;
    }
    fl_pack(dst, fl_format_of(to_bits), negative, &mag, 0, 0);
}

LARVA_API void larva_panic(int32_t code, int64_t a, int64_t b) {
    fflush(stdout);
    switch (code) {
    case 1: fprintf(stderr, "larva panic: index %lld out of bounds for length %lld\n", (long long)a, (long long)b); break;
    case 2: fputs("larva panic: division by zero\n", stderr); break;
    case 4: fprintf(stderr, "larva panic: invalid array length %lld\n", (long long)a); break;
    case 5: fputs("larva panic: null reference\n", stderr); break;
    case 7: fputs("larva panic: an exception escaped a destructor while another was being handled\n", stderr); break;
    case 8: fputs("larva panic: JavaScript is reached only from WebAssembly (build with --target wasm-llvm)\n", stderr); break;
    default: fprintf(stderr, "larva panic: trap %d\n", code); break;
    }
    fflush(stderr);
    larva_exit(101);
}

#pragma optimize("s", on) /* cold: compiled for size (see COLD) */
/* ── Entry point ─────────────────────────────────────────────────── */

typedef int64_t (*EntryFn)(int64_t, int64_t, int64_t, int64_t);
typedef double (*EntryF64Fn)(int64_t, int64_t, int64_t, int64_t);
typedef int64_t (*EntryInfoFn)(void);

static int64_t uncaught_type;

#ifdef _WIN32
static int larva_filter(EXCEPTION_POINTERS *pointers) {
    EXCEPTION_RECORD *record = pointers->ExceptionRecord;
    if (record->ExceptionCode != LARVA_EXCEPTION || record->NumberParameters < 2)
        return EXCEPTION_CONTINUE_SEARCH;
    uncaught_type = (int64_t)record->ExceptionInformation[1];
    return EXCEPTION_EXECUTE_HANDLER;
}
#endif

static void print_stats(void) {
    int64_t live_heap = 0, live_gc = 0;
    for (size_t i = 0; i < live.capacity; i++) {
        if (live.entries[i].key > 1) {
            if (live.entries[i].kind == KIND_HEAP || live.entries[i].kind == KIND_PAYLOAD)
                live_heap++;
            else
                live_gc++;
        }
    }
    for (size_t c = 0; c < chunk_count; c++)
        for (uint32_t s = 0; s < chunks[c]->bump; s++)
            if (((GcHeader *)chunk_slot(chunks[c], s))->domain != SLOT_FREE)
                live_gc++;
    for (size_t index = 0; index < nursery_used_blocks; index++) {
        NurseryBlock *block = &nursery_blocks[index];
        if (block->state != BLOCK_RETAINED)
            continue;
        for (uint32_t at = 0; at < block->used;) {
            GcHeader *header = (GcHeader *)(block_start(index) + at);
            if (header->age != AGE_YOUNG && !(header->flags & FLAG_FORWARDED))
                live_gc++;
            at += (uint32_t)total_bytes(payload_bytes(header));
        }
    }
    fprintf(stderr, "larva stats: allocations %lld, frees %lld, live heap %lld, live gc %lld, collections %lld (%lld minor), collected %lld, errors %lld\n",
        (long long)allocations, (long long)frees, (long long)live_heap, (long long)live_gc, (long long)collections, (long long)minors,
        (long long)collected, (long long)errors);
    fprintf(stderr, "larva stats: minor collections %.1f ms, major %.1f ms, barrier calls %lld, promoted %lld, pinned %lld, retained blocks %lld\n",
        minor_ns / 1e6, major_ns / 1e6, (long long)barrier_calls, (long long)promoted_total, (long long)pinned_total, (long long)retained_blocks);
    fprintf(stderr, "larva stats: minor phases: roots %.1f ms, copy %.1f ms, blocks %.1f ms; live table %zu\n",
        minor_roots_ns / 1e6, minor_copy_ns / 1e6, minor_blocks_ns / 1e6, live.capacity);
    fprintf(stderr, "larva stats: remembered+cards part of copy %.1f ms\n", minor_cards_ns / 1e6);
    fprintf(stderr, "larva stats: safepoint calls %lld\n", (long long)poll_calls);
    fprintf(stderr, "larva stats: sync handles alive %lld\n", (long long)sync_handles);
    fprintf(stderr, "larva stats: cards %lld, slots %lld, remembered %lld\n", (long long)cards_scanned, (long long)slots_evacuated, (long long)remembered_scanned);
}

#ifdef _WIN32
static int run(EntryFn entry, EntryF64Fn entry_f64, int64_t *arguments, int kind, int64_t *result, double *real) {
    __try {
        if (kind == 4)
            *real = entry_f64(arguments[0], arguments[1], arguments[2], arguments[3]);
        else
            *result = entry(arguments[0], arguments[1], arguments[2], arguments[3]);
        return 0;
    } __except (larva_filter(GetExceptionInformation())) {
        return 1;
    }
}
#else
/* The exception in flight, set by compiled code (which also defines these, weakly): one per thread. */
LARVA_API THREAD_LOCAL void *larva_exception;
LARVA_API THREAD_LOCAL int64_t larva_exception_type;

static int run(EntryFn entry, EntryF64Fn entry_f64, int64_t *arguments, int kind, int64_t *result, double *real) {
    if (kind == 4)
        *real = entry_f64(arguments[0], arguments[1], arguments[2], arguments[3]);
    else
        *result = entry(arguments[0], arguments[1], arguments[2], arguments[3]);
    if (!larva_exception)
        return 0;
    uncaught_type = larva_exception_type;
    return 1;
}
#endif

#ifdef _WIN32
/* A crash the program did not catch: where it happened and the frames above it (as image+offset, which the linker map
   that LARVA_MAP=1 asks for turns into function names). */
static LONG WINAPI report_crash(EXCEPTION_POINTERS *info) {
    fflush(stdout);
    EXCEPTION_RECORD *record = info->ExceptionRecord;
    fprintf(stderr, "larva crash: exception 0x%08lx", (unsigned long)record->ExceptionCode);
    if (record->ExceptionCode == EXCEPTION_ACCESS_VIOLATION && record->NumberParameters >= 2)
        fprintf(stderr, " (%s 0x%llx)", record->ExceptionInformation[0] ? "writing" : "reading", (unsigned long long)record->ExceptionInformation[1]);
    fputc('\n', stderr);
    CONTEXT context = *info->ContextRecord;
    fprintf(stderr, "  rax %llx rbx %llx rcx %llx rdx %llx rsi %llx rdi %llx\n  r8 %llx r9 %llx r12 %llx r13 %llx r14 %llx r15 %llx\n",
        (unsigned long long)context.Rax, (unsigned long long)context.Rbx, (unsigned long long)context.Rcx, (unsigned long long)context.Rdx,
        (unsigned long long)context.Rsi, (unsigned long long)context.Rdi, (unsigned long long)context.R8, (unsigned long long)context.R9,
        (unsigned long long)context.R12, (unsigned long long)context.R13, (unsigned long long)context.R14, (unsigned long long)context.R15);
    for (int frame = 0; frame < 24 && context.Rip != 0; frame++) {
        DWORD64 image_base = 0;
        PRUNTIME_FUNCTION function = RtlLookupFunctionEntry(context.Rip, &image_base, NULL);
        char name[MAX_PATH] = "?";
        if (image_base) {
            GetModuleFileNameA((HMODULE)image_base, name, sizeof name);
            const char *slash = strrchr(name, '\\');
            if (slash)
                memmove(name, slash + 1, strlen(slash));
        }
        fprintf(stderr, "  at %s+0x%llx\n", name, (unsigned long long)(context.Rip - image_base));
        if (!function)
            break;
        PVOID handler_data;
        DWORD64 establisher;
        RtlVirtualUnwind(UNW_FLAG_NHANDLER, image_base, context.Rip, function, &context, &handler_data, &establisher, NULL);
    }
    fflush(stderr);
    return EXCEPTION_CONTINUE_SEARCH;
}
#endif

/* The runtime's settings, from the environment (once, before any Larva code runs). */
static void runtime_settings(void) {
#ifdef _WIN32
    SetUnhandledExceptionFilter(report_crash);
#endif
#ifdef LARVA_DIAGNOSTICS
    const char *setting = getenv("LARVA_GC_STRESS");
    stress = setting && *setting && strcmp(setting, "0") != 0;
    setting = getenv("LARVA_GC_NOSMALL");
    small_disabled = setting && *setting && strcmp(setting, "0") != 0;
    setting = getenv("LARVA_GC_QUARANTINE");
    quarantine = setting && *setting && strcmp(setting, "0") != 0;
    setting = getenv("LARVA_GC_THRESHOLD");
    if (setting && atoll(setting) > 0)
    {
        threshold = atoll(setting);
        fixed_threshold = 1;
    }
    setting = getenv("LARVA_GC_VERIFY");
    verify = setting && *setting && strcmp(setting, "0") != 0;
    setting = getenv("LARVA_GC_GENERATIONS");
    generations_off = setting && strcmp(setting, "0") == 0;
    setting = getenv("LARVA_GC_NURSERY");
    if (setting && atoll(setting) > 0)
        nursery_target = (size_t)atoll(setting);
    setting = getenv("LARVA_STATS");
    stats_enabled = setting && *setting && strcmp(setting, "0") != 0;
    setting = getenv("LARVA_GC_THREADS");
    if (setting && atoll(setting) > 0)
        gc_threads_setting = (int)atoll(setting);
#endif
    nursery_disabled = small_disabled || quarantine;
    update_fast();
    update_poll_pending();
}

#if defined(_WIN32) && !defined(LARVA_SHARED_RUNTIME)
/*
 * A native library built from Larva code (functions with `[Export]`): the runtime reads its settings when the library
 * is loaded. An executable never calls this (its entry is main).
 */
BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved) {
    (void)instance;
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
        runtime_settings();
    return TRUE;
}
#endif

/* Runs the program: arguments from the command line, the result printed, settings from the environment. */
#if defined(_WIN32) && !defined(LARVA_NO_CRT)
/* With the C library's stdio the console shows the UTF-8 bytes in its own code page: it is set to UTF-8 while the program runs. */
static UINT console_output_cp, console_input_cp;
static void restore_console_cp(void) {
    if (console_output_cp)
        SetConsoleOutputCP(console_output_cp);
    if (console_input_cp)
        SetConsoleCP(console_input_cp);
}
static void console_utf8(void) {
    console_output_cp = GetConsoleOutputCP();
    console_input_cp = GetConsoleCP();
    if (console_output_cp == 0 && console_input_cp == 0)
        return;  /* no console */
    SetConsoleOutputCP(CP_UTF8);
    SetConsoleCP(CP_UTF8);
    atexit(restore_console_cp);
}
#endif

static int program_main(int argc, char **argv, EntryFn entry, EntryF64Fn entry_f64, EntryInfoFn entry_info) {
#if defined(_WIN32) && !defined(LARVA_NO_CRT)
    console_utf8();
#endif
    runtime_settings();
    main_record.os = 0;
    int64_t info = entry_info();
    int arity = (int)(info & 0xFF), kind = (int)(info >> 8 & 0xFF), text = (int)(info >> 16 & 1);
    int counting_only = (int)(info >> 17 & 1);
    counted_program = (int)(info >> 18 & 1);
    if (counting_only) {
        /* Nothing traces (reference counting alone): no nursery, every object is old and freed when its count reaches 0. */
        nursery_disabled = 1;
        update_fast();
    }
    keep_arguments(argc, argv);
    if (!text && argc - 1 != arity) {
        fprintf(stderr, "usage: %s%s (%d integer argument%s)\n", argv[0], arity ? " <arguments>" : "", arity, arity == 1 ? "" : "s");
        return 2;
    }
    int64_t arguments[4] = {0, 0, 0, 0};
    for (int i = 0; i < arity; i++) {
        const char *text = argv[i + 1];
        if (strcmp(text, "true") == 0 || strcmp(text, "True") == 0)
            arguments[i] = 1;
        else if (strcmp(text, "false") == 0 || strcmp(text, "False") == 0)
            arguments[i] = 0;
        else
            arguments[i] = _strtoi64(text, NULL, 10);
    }

    int64_t result = 0;
    double real = 0;
    if (run(entry, entry_f64, arguments, kind, &result, &real) != 0) {
        fflush(stdout);
        fprintf(stderr, "larva: unhandled exception (type id %lld)\n", (long long)uncaught_type);
        return 1;
    }
    switch (kind) {
    case 1: printf("%lld\n", (long long)result); break;
    case 2: printf("%llu\n", (unsigned long long)result); break;
    case 3: puts(result ? "True" : "False"); break;
    case 4: printf("%.17g\n", real); break;
    default: break;
    }
    fflush(stdout);
    if (stats_enabled) {
        if (!counting_only)
            collect(0);  /* (counting alone: what is still live is what the counts kept, leaks included) */
        print_stats();
    }
    return kind == 5 ? (int)result : 0; /* a program's result is its exit code */
}

#if defined(LARVA_SHARED_RUNTIME) && !defined(_WIN32)

/* A program linked against liblarva_rt.so starts here: its main hands over the command line and its entry wrappers. */
LARVA_API int larva_run_main_args(int argc, char **argv, EntryFn entry, EntryF64Fn entry_f64, EntryInfoFn entry_info) {
    return program_main(argc, argv, entry, entry_f64, entry_info);
}

#elif defined(LARVA_SHARED_RUNTIME)

/*
 * A program linked against larva_rt.dll starts here (its own entry only calls this): the command line comes from
 * Windows, since the runtime's C library does not parse it for a DLL.
 */
LARVA_API int larva_run_main(EntryFn entry, EntryF64Fn entry_f64, EntryInfoFn entry_info) {
    int argc = 0;
    LPWSTR *wide = CommandLineToArgvW(GetCommandLineW(), &argc);
    char **argv = (char **)calloc((size_t)argc + 1, sizeof(char *));
    if (!wide || !argv)
        fail_alloc();
    for (int i = 0; i < argc; i++) {
        int length = WideCharToMultiByte(CP_UTF8, 0, wide[i], -1, NULL, 0, NULL, NULL);
        argv[i] = (char *)malloc((size_t)length);
        if (!argv[i])
            fail_alloc();
        WideCharToMultiByte(CP_UTF8, 0, wide[i], -1, argv[i], length, NULL, NULL);
    }
    LocalFree(wide);
    return program_main(argc, argv, entry, entry_f64, entry_info);
}

#else

/* Generated by the compiler for the program's entry function (arguments and result widened to 64 bits). */
extern int64_t larva_entry(int64_t a0, int64_t a1, int64_t a2, int64_t a3);
extern double larva_entry_f64(int64_t a0, int64_t a1, int64_t a2, int64_t a3);
/* arity | result kind << 8 (0 unit, 1 signed, 2 unsigned, 3 bool, 4 float) | argument kinds << 16 (2 bits each). */
extern int64_t larva_entry_info(void);

int main(int argc, char **argv) {
    return program_main(argc, argv, larva_entry, larva_entry_f64, larva_entry_info);
}

#endif

#ifdef LARVA_NO_CRT
/*
 * The executable's entry point (no C library starts it): the command line split as the C library split it (spaces apart
 * outside quotes; 2n backslashes and a quote: n backslashes and a quote that opens or closes; 2n+1: n and a literal quote;
 * "" inside quotes: a literal quote), each argument in UTF-8, then main; what it returns is the exit code.
 */
static char *rt_utf8(const wchar_t *text, int length) {
    int size = WideCharToMultiByte(CP_UTF8, 0, text, length, NULL, 0, NULL, NULL);
    char *bytes = (char *)rt_malloc((size_t)size + 1);
    if (!bytes)
        fail_alloc();
    WideCharToMultiByte(CP_UTF8, 0, text, length, bytes, size, NULL, NULL);
    bytes[size] = 0;
    return bytes;
}

static char **rt_arguments(int *count) {
    const wchar_t *line = GetCommandLineW();
    size_t length = wcslen(line);
    char **arguments = (char **)rt_calloc(length / 2 + 2, sizeof(char *));
    wchar_t *word = (wchar_t *)rt_malloc((length + 1) * sizeof(wchar_t));
    if (!arguments || !word)
        fail_alloc();
    int n = 0;
    const wchar_t *at = line;
    /* The program's name: up to the closing quote, or the first space (no escapes). */
    int w = 0;
    if (*at == L'"') {
        at++;
        while (*at && *at != L'"')
            word[w++] = *at++;
        if (*at)
            at++;
    } else {
        while (*at && *at != L' ' && *at != L'\t')
            word[w++] = *at++;
    }
    arguments[n++] = rt_utf8(word, w);
    for (;;) {
        while (*at == L' ' || *at == L'\t')
            at++;
        if (!*at)
            break;
        w = 0;
        int quoted = 0;
        while (*at && (quoted || (*at != L' ' && *at != L'\t'))) {
            if (*at == L'\\') {
                int slashes = 0;
                while (*at == L'\\') {
                    slashes++;
                    at++;
                }
                if (*at == L'"') {
                    for (int i = 0; i < slashes / 2; i++)
                        word[w++] = L'\\';
                    if (slashes % 2) {
                        word[w++] = L'"';
                        at++;
                    }
                } else {
                    for (int i = 0; i < slashes; i++)
                        word[w++] = L'\\';
                }
            } else if (*at == L'"') {
                if (quoted && at[1] == L'"') {
                    word[w++] = L'"';
                    at += 2;
                } else {
                    quoted = !quoted;
                    at++;
                }
            } else {
                word[w++] = *at++;
            }
        }
        arguments[n++] = rt_utf8(word, w);
    }
    rt_free(word);
    *count = n;
    return arguments;
}

void __stdcall larva_crt_start(void) {
    int count;
    char **arguments = rt_arguments(&count);
    rt_exit(main(count, arguments));
}
#endif
#pragma optimize("", on)

/* Whether the address is in this thread's stack, below the caller's frames. The main thread's top is only set with the first
   other thread, so it is asked for here: without it every value built on the stack would be looked for in the heap. */
static int on_own_stack(uintptr_t address) {
    LarvaThread *me = this_thread ? this_thread : &main_record;
    if (!me->stack_high) {
#ifdef _WIN32
        ULONG_PTR low, high;
        GetCurrentThreadStackLimits(&low, &high);
        me->stack_high = (uintptr_t)high;
#else
        me->stack_high = this_stack_high();
#endif
    }
    return address >= (uintptr_t)&address && address < me->stack_high;
}


/*
 * The write barrier for a store through a reference or pointer (`&mut`, `*mut`), whose owner compiled code does not know:
 * `size` bytes of handles were stored at `slot`. Nothing to do when the slot is young (the nursery), on this thread's stack
 * or in memory that is not a gc object (heap cells and globals are scanned as roots). The owner of a pinned nursery object
 * comes from its retained block, of a small object from its chunk, of a borrowed one from this thread's pins, of a large
 * one from the large-object index (rebuilt here when a large object was made or freed since).
 */
LARVA_API void larva_gc_wb_at(void *slot, int64_t size) {
    uintptr_t address = (uintptr_t)slot;
    if (!slot)
        return;
    if (in_nursery(slot)) {
        /* Young, unless its block was retained by a pin: then the object is old in place, and the barrier applies. */
        if (nursery_blocks[(size_t)((char *)slot - nursery_low) / NURSERY_BLOCK].state != BLOCK_RETAINED)
            return;
        void *object = nursery_object(address);
        if (object)
            larva_gc_wb(object, slot, size);
        return;
    }
    if (on_own_stack(address))
        return;
    if (address >= small_low && address < small_high) {
        uintptr_t base = address & ~(uintptr_t)(CHUNK - 1);
        if (chunk_map[(base - small_low) / CHUNK]) {
            Chunk *chunk = (Chunk *)base;
            uintptr_t offset = address - base;
            if (offset < CHUNK_DATA)
                return;
            size_t index = (offset - CHUNK_DATA) / chunk->block;
            if (index >= chunk->bump)
                return;
            GcHeader *header = (GcHeader *)chunk_slot(chunk, index);
            if (header->domain != SLOT_FREE)
                larva_gc_wb((char *)header + GC_HEADER, slot, size);
            return;
        }
    }
    char *pinned = pinned_around(address);
    if (pinned) {
        larva_gc_wb(pinned, slot, size);
        return;
    }
    int locked = rt_enter();
    if (large_index_stale)
        index_large();
    if (large_count > 0 && address >= large_starts[0]) {
        size_t low = 0, high = large_count;
        while (high - low > 1) {
            size_t middle = (low + high) / 2;
            if (large_starts[middle] <= address)
                low = middle;
            else
                high = middle;
        }
        Entry *e = table_find(&live, large_starts[low]);
        if (e && e->kind == KIND_GC && address < large_ends[low]) {
            rt_leave(locked);
            larva_gc_wb((void *)large_starts[low], slot, size);
            return;
        }
    }
    rt_leave(locked);
}
