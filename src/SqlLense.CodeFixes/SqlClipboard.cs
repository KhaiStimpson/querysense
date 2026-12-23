using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SqlLense.CodeFixes
{
    /// <summary>Puts text on the Windows clipboard through Win32, so it works from any thread and needs no WPF.</summary>
    public static class SqlClipboard
    {
        private const uint CfUnicodeText = 13;
        private const uint GmemMoveable = 0x0002;

        /// <summary>False off Windows, where the copy actions are not offered.</summary>
        public static bool IsAvailable => Override != null || RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        /// <summary>Test hook: receives the text instead of the clipboard when set.</summary>
        internal static Action<string>? Override { get; set; }

        public static bool TrySetText(string text)
        {
            if (Override != null)
            {
                Override(text);
                return true;
            }

            if (!IsAvailable)
            {
                return false;
            }

            // Another process may hold the clipboard for a moment.
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        return EmptyClipboard() && SetUnicodeText(text);
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }

#pragma warning disable SR5010 // A short, capped retry in a synchronous API: nothing signals when the clipboard is free.
                Thread.Sleep(20);
#pragma warning restore SR5010
            }

            return false;
        }

        private static bool SetUnicodeText(string text)
        {
            int bytes = (text.Length + 1) * 2;
            IntPtr handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            IntPtr target = GlobalLock(handle);
            if (target == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                Marshal.WriteInt16(target, text.Length * 2, 0);
            }
            finally
            {
                GlobalUnlock(handle);
            }

            if (SetClipboardData(CfUnicodeText, handle) == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }

            // The clipboard owns the memory now.
            return true;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr owner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr memory);
    }
}
