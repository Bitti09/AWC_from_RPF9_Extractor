using System.Runtime.InteropServices;

namespace Awc.Plugin.Lotus.Compression;

/// <summary>Thrown when a post-ensmallening block requires Oodle but no user-provided library was found.</summary>
public sealed class OodleUnavailableException(string message) : DllNotFoundException(message);

/// <summary>
/// P/Invoke loader for a user-provided Oodle library (<c>liboo2corelinux64.so</c>,
/// <c>oo2core_*_win64.dll</c>, <c>liboo2coremac64.dylib</c>). Never bundles Oodle binaries.
/// </summary>
public static unsafe class OodleNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OodleLzDecompressDelegate(
        byte* srcBuf,
        nint srcLen,
        byte* dstBuf,
        nint dstLen,
        int fuzzSafe,
        int checkCrc,
        int verbosity,
        nint decBufBase,
        nint decBufSize,
        nint fpCallback,
        nint callbackUserData,
        nint decoderMemory,
        nint decoderMemorySize,
        int threadPhase);

    private static readonly Lock Sync = new();
    private static nint _handle;
    private static OodleLzDecompressDelegate? _decompress;
    private static string? _configuredPath;

    private static readonly string[] DefaultNames =
    [
        "liboo2corelinux64.so",
        "oo2core_9_win64.dll",
        "oo2core_8_win64.dll",
        "oo2core_7_win64.dll",
        "liboo2coremac64.dylib",
    ];

    public static string? ConfiguredPath
    {
        get { lock (Sync) return _configuredPath; }
        set
        {
            lock (Sync)
            {
                if (string.Equals(_configuredPath, value, StringComparison.Ordinal)) return;
                _configuredPath = value;
                UnloadLocked();
            }
        }
    }

    public static bool IsAvailable
    {
        get
        {
            lock (Sync)
            {
                return EnsureLoadedLocked();
            }
        }
    }

    public static void Decompress(ReadOnlySpan<byte> compressed, Span<byte> decompressed)
    {
        OodleLzDecompressDelegate fn;
        lock (Sync)
        {
            if (!EnsureLoadedLocked() || _decompress is null)
            {
                throw new OodleUnavailableException(
                    "Oodle library not found. Provide liboo2corelinux64.so / oo2core_*_win64.dll in Settings.");
            }
            fn = _decompress;
        }

        fixed (byte* srcPtr = compressed)
        fixed (byte* dstPtr = decompressed)
        {
            nint result = fn(
                srcPtr,
                compressed.Length,
                dstPtr,
                decompressed.Length,
                fuzzSafe: 1,
                checkCrc: 0,
                verbosity: 0,
                0, 0, 0, 0, 0, 0,
                threadPhase: 0);

            if (result < 0 || result != decompressed.Length)
            {
                throw new InvalidDataException($"Oodle decompression failed (returned {result}, expected {decompressed.Length}).");
            }
        }
    }

    private static bool EnsureLoadedLocked()
    {
        if (_decompress is not null) return true;

        if (!string.IsNullOrWhiteSpace(_configuredPath) && TryLoadCandidate(_configuredPath))
        {
            return true;
        }

        foreach (string name in DefaultNames)
        {
            if (TryLoadCandidate(name))
            {
                return true;
            }
            string local = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(local) && TryLoadCandidate(local))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryLoadCandidate(string pathOrName)
    {
        if (!NativeLibrary.TryLoad(pathOrName, out nint lib))
        {
            return false;
        }

        if (!NativeLibrary.TryGetExport(lib, "OodleLZ_Decompress", out nint export))
        {
            NativeLibrary.Free(lib);
            return false;
        }

        _handle = lib;
        _decompress = Marshal.GetDelegateForFunctionPointer<OodleLzDecompressDelegate>(export);
        return true;
    }

    private static void UnloadLocked()
    {
        _decompress = null;
        if (_handle != 0)
        {
            NativeLibrary.Free(_handle);
            _handle = 0;
        }
    }
}
