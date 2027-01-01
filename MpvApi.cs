using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace PlayerShell
{
    public static class MpvApi
    {
        private const string Dll = "libmpv-2.dll";

        // libmpv formats (mpv_format.h)
        private const uint MPV_FORMAT_FLAG = 3;
        private const uint MPV_FORMAT_DOUBLE = 5;

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mpv_create();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int mpv_initialize(IntPtr ctx);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_terminate_destroy(IntPtr ctx);
        [DllImport(Dll, EntryPoint = "mpv_set_option_string", CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_set_option_string_raw(IntPtr ctx, IntPtr name, IntPtr data);
        [DllImport(Dll, EntryPoint = "mpv_set_property_string", CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_set_property_string_raw(IntPtr ctx, IntPtr name, IntPtr data);

        // libmpv expects UTF-8 for string values; default DllImport CharSet.Ansi corrupts non-ASCII text
        // (e.g. log-file path under a Chinese user profile, non-ASCII HTTP header values).
        private static IntPtr AllocUtf8(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            IntPtr p = Marshal.AllocHGlobal(b.Length + 1);
            Marshal.Copy(b, 0, p, b.Length);
            Marshal.WriteByte(p, b.Length, 0);
            return p;
        }

        public static int mpv_set_option_string(IntPtr ctx, string name, string data)
        {
            IntPtr n = IntPtr.Zero, d = IntPtr.Zero;
            try { n = AllocUtf8(name); d = AllocUtf8(data); return mpv_set_option_string_raw(ctx, n, d); }
            finally
            {
                if (n != IntPtr.Zero) Marshal.FreeHGlobal(n);
                if (d != IntPtr.Zero) Marshal.FreeHGlobal(d);
            }
        }

        public static int mpv_set_property_string(IntPtr ctx, string name, string data)
        {
            IntPtr n = IntPtr.Zero, d = IntPtr.Zero;
            try { n = AllocUtf8(name); d = AllocUtf8(data); return mpv_set_property_string_raw(ctx, n, d); }
            finally
            {
                if (n != IntPtr.Zero) Marshal.FreeHGlobal(n);
                if (d != IntPtr.Zero) Marshal.FreeHGlobal(d);
            }
        }
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr mpv_get_property_string(IntPtr ctx, string name);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void mpv_free(IntPtr data);
        [DllImport(Dll, EntryPoint = "mpv_command", CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_command_raw(IntPtr ctx, IntPtr args);
        [DllImport(Dll, EntryPoint = "mpv_command_async", CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_command_async_raw(IntPtr ctx, ulong requestId, IntPtr args);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

        // Typed getters: zero string allocation / UTF8 decode / double.TryParse on hot timer paths
        [DllImport(Dll, EntryPoint = "mpv_get_property", CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_get_prop_double(IntPtr ctx, string name, uint format, ref double data);

        [DllImport(Dll, EntryPoint = "mpv_get_property", CallingConvention = CallingConvention.Cdecl)]
        private static extern int mpv_get_prop_flag(IntPtr ctx, string name, uint format, ref int data);

        public static string Get(IntPtr ctx, string name)
        {
            if (ctx == IntPtr.Zero) return "";
            IntPtr p = IntPtr.Zero;
            try
            {
                p = mpv_get_property_string(ctx, name);
                if (p == IntPtr.Zero) return "";
                return Marshal.PtrToStringUTF8(p) ?? "";
            }
            catch { return ""; }
            finally { if (p != IntPtr.Zero) mpv_free(p); }
        }

        public static int Set(IntPtr ctx, string name, string val) => mpv_set_property_string(ctx, name, val ?? "");

        public static double GetDouble(IntPtr ctx, string name)
        {
            string s = Get(ctx, name);
            double v;
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }

        public static double GetDoubleFast(IntPtr ctx, string name)
        {
            if (ctx == IntPtr.Zero) return 0;
            try
            {
                double v = 0;
                int rc = mpv_get_prop_double(ctx, name, MPV_FORMAT_DOUBLE, ref v);
                if (rc >= 0) return v;
                return GetDouble(ctx, name);
            }
            catch { return GetDouble(ctx, name); }
        }

        public static bool GetBoolFast(IntPtr ctx, string name)
        {
            if (ctx == IntPtr.Zero) return false;
            try
            {
                int v = 0;
                int rc = mpv_get_prop_flag(ctx, name, MPV_FORMAT_FLAG, ref v);
                if (rc >= 0) return v != 0;
                return Get(ctx, name) == "yes";
            }
            catch { return Get(ctx, name) == "yes"; }
        }

        private static IntPtr BuildArgsBlock(string[] args, out List<IntPtr> handles)
        {
            int ptrSize = IntPtr.Size;
            IntPtr block = Marshal.AllocHGlobal(ptrSize * (args.Length + 1));
            handles = new List<IntPtr>(args.Length);
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    byte[] b = Encoding.UTF8.GetBytes(args[i] ?? "");
                    IntPtr s = Marshal.AllocHGlobal(b.Length + 1);
                    Marshal.Copy(b, 0, s, b.Length);
                    Marshal.WriteByte(s, b.Length, 0);
                    handles.Add(s);
                    Marshal.WriteIntPtr(block, i * ptrSize, s);
                }
                Marshal.WriteIntPtr(block, args.Length * ptrSize, IntPtr.Zero);
                return block;
            }
            catch
            {
                foreach (var h in handles) Marshal.FreeHGlobal(h);
                handles.Clear();
                Marshal.FreeHGlobal(block);
                throw;
            }
        }

        private static void FreeArgsBlock(IntPtr block, List<IntPtr> handles)
        {
            foreach (var h in handles) Marshal.FreeHGlobal(h);
            Marshal.FreeHGlobal(block);
        }

        public static int Cmd(IntPtr ctx, params string[] args)
        {
            if (ctx == IntPtr.Zero || args == null || args.Length == 0) return -1;
            List<IntPtr> handles;
            IntPtr block = BuildArgsBlock(args, out handles);
            try { return mpv_command_raw(ctx, block); }
            finally { FreeArgsBlock(block, handles); }
        }

        /// <summary>Non-blocking command dispatch: returns as soon as the command is queued, so a slow
        /// network subtitle/video load never freezes the WinForms UI thread. Command replies must be
        /// drained via DrainEvents to prevent mpv's event queue from growing.</summary>
        public static int CmdAsync(IntPtr ctx, ulong requestId, params string[] args)
        {
            if (ctx == IntPtr.Zero || args == null || args.Length == 0) return -1;
            List<IntPtr> handles;
            IntPtr block = BuildArgsBlock(args, out handles);
            try { return mpv_command_async_raw(ctx, requestId, block); }
            finally { FreeArgsBlock(block, handles); }
        }

        /// <summary>Non-blocking drain of pending mpv events (command replies etc.). Call from a timer;
        /// returns number of events consumed, capped to avoid starving the UI thread.</summary>
        public static int DrainEvents(IntPtr ctx, int maxEvents = 64)
        {
            if (ctx == IntPtr.Zero) return 0;
            int n = 0;
            try
            {
                while (n < maxEvents)
                {
                    IntPtr ep = mpv_wait_event(ctx, 0);
                    if (ep == IntPtr.Zero) break;
                    // event id 0 = MPV_EVENT_NONE => queue empty
                    if (Marshal.ReadInt32(ep) == 0) break;
                    n++;
                }
            }
            catch { }
            return n;
        }
    }
}
