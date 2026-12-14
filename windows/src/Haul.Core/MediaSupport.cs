using System.Runtime.InteropServices;

namespace Haul.Core;

/// <summary>What this PC can play, asked from Windows' media framework (Media Foundation).</summary>
public static partial class MediaSupport
{
    /// <summary>
    /// True when Media Foundation has a hardware AV1 decoder (recent GPUs, with Microsoft's free
    /// "AV1 Video Extension", preinstalled on most Windows 11 PCs). Then Media Player plays 4K AV1 smoothly.
    /// False on other systems, on Windows "N" editions without media features, and on any error.
    /// </summary>
    public static bool HasHardwareAV1Decoder()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (MFStartup(MF_VERSION, MFSTARTUP_LITE) < 0) return false;
            try
            {
                var input = new RegisterTypeInfo { MajorType = MFMediaType_Video, SubType = MFVideoFormat_AV1 };
                int hr = MFTEnumEx(MFT_CATEGORY_VIDEO_DECODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                    ref input, IntPtr.Zero, out IntPtr activates, out uint count);
                if (hr < 0) return false;
                for (int i = 0; i < count; i++)
                    Marshal.Release(Marshal.ReadIntPtr(activates, i * IntPtr.Size));
                Marshal.FreeCoTaskMem(activates);
                return count > 0;
            }
            finally { MFShutdown(); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false;
        }
    }

    const uint MF_VERSION = 0x00020070;
    const uint MFSTARTUP_LITE = 1;
    const uint MFT_ENUM_FLAG_HARDWARE = 0x04;
    const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x40;
    static readonly Guid MFT_CATEGORY_VIDEO_DECODER = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_AV1 = new("31305641-0000-0010-8000-00aa00389b71"); // FOURCC 'AV01'

    [StructLayout(LayoutKind.Sequential)]
    struct RegisterTypeInfo
    {
        public Guid MajorType;
        public Guid SubType;
    }

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    private static partial int MFTEnumEx(Guid category, uint flags, ref RegisterTypeInfo inputType, IntPtr outputType,
        out IntPtr activates, out uint count);
}
