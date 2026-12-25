using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace NINA.Plugin.Livestack {

    internal class CFitsioExtensions {
        private const int FLEN_KEYWORD = 75;
        private const int FLEN_COMMENT = 73;

        static CFitsioExtensions() {
            // Reuse N.I.N.A.'s existing CFITSIO preload path before the diskfile
            // P/Invokes run, otherwise these calls can bind before CfitsioNative
            // has loaded the native library from External\x64\Cfitsio.
            RuntimeHelpers.RunClassConstructor(typeof(NINA.Image.FileFormat.FITS.CfitsioNative).TypeHandle);
        }

        [DllImport("cfitsionative.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, EntryPoint = "ffdkinit")]
        private static extern int _fits_create_diskfile(out nint fptr, [MarshalAs(UnmanagedType.LPStr)] string filename, out int status);

        public static int fits_create_diskfile(out nint fptr, string filename, out int status) {
            return _fits_create_diskfile(out fptr, ToExtendedLengthPath(filename), out status);
        }

        [DllImport("cfitsionative.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, EntryPoint = "ffdkopn")]
        private static extern int _fits_open_diskfile(out nint fptr, [MarshalAs(UnmanagedType.LPStr)] string filename, int iomode, out int status);

        public static int fits_open_diskfile(out nint fptr, string filename, int iomode, out int status) {
            return _fits_open_diskfile(out fptr, ToExtendedLengthPath(filename), iomode, out status);
        }

        /// <summary>
        /// CFITSIO opens files through the C runtime, which rejects paths of 260 or more characters.
        /// The extended-length form of a path is exempt from that limit, for local drives and network shares alike.
        /// </summary>
        internal static string ToExtendedLengthPath(string path) {
            string fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)) {
                return fullPath;
            }
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) {
                return @"\\?\UNC\" + fullPath[2..];
            }
            return @"\\?\" + fullPath;
        }

        [DllImport("cfitsionative.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "ffgpxv")]
        public static extern int fits_read_pix(nint fptr, NINA.Image.FileFormat.FITS.CfitsioNative.DATATYPE datatype, IntPtr firstpix, long nelem, nint nulval, nint array, out int anynul, out int status);

        // fits_read_key_double      ffgkyd
        [DllImport("cfitsionative.dll", CharSet = CharSet.Ansi, EntryPoint = "ffgkyd", CallingConvention = CallingConvention.Cdecl)]
        private static extern int _fits_read_key_double(
            IntPtr fptr,
            [MarshalAs(UnmanagedType.LPStr, SizeConst = FLEN_KEYWORD)] string keyname,
            out double value,
            [MarshalAs(UnmanagedType.LPStr, SizeConst = FLEN_COMMENT)] StringBuilder comm,
            out int status);

        public static double fits_read_key_double(IntPtr fptr, string keyname) {
            _fits_read_key_double(fptr, keyname, out var value, null, out var status);
            NINA.Image.FileFormat.FITS.CfitsioNative.CheckStatus("fits_read_key_long", status);
            return value;
        }

        // fits_read_key_double      ffgkye
        [DllImport("cfitsionative.dll", CharSet = CharSet.Ansi, EntryPoint = "ffgkye", CallingConvention = CallingConvention.Cdecl)]
        private static extern int _fits_read_key_float(
            IntPtr fptr,
            [MarshalAs(UnmanagedType.LPStr, SizeConst = FLEN_KEYWORD)] string keyname,
            out float value,
            [MarshalAs(UnmanagedType.LPStr, SizeConst = FLEN_COMMENT)] StringBuilder comm,
            out int status);

        public static float fits_read_key_float(IntPtr fptr, string keyname) {
            _fits_read_key_float(fptr, keyname, out var value, null, out var status);
            NINA.Image.FileFormat.FITS.CfitsioNative.CheckStatus("fits_read_key_long", status);
            return value;
        }

        // fits_read_key_double      ffgkyj
        [DllImport("cfitsionative.dll", CharSet = CharSet.Ansi, EntryPoint = "ffgkyj", CallingConvention = CallingConvention.Cdecl)]
        private static extern int _fits_read_key_lng(
            IntPtr fptr,
            [MarshalAs(UnmanagedType.LPStr, SizeConst = FLEN_KEYWORD)] string keyname,
            out long value,
            [MarshalAs(UnmanagedType.LPStr, SizeConst = FLEN_COMMENT)] StringBuilder comm,
            out int status);

        public static long fits_read_key_lng(IntPtr fptr, string keyname) {
            _fits_read_key_lng(fptr, keyname, out var value, null, out var status);
            NINA.Image.FileFormat.FITS.CfitsioNative.CheckStatus("fits_read_key_long", status);
            return value;
        }
    }
}
