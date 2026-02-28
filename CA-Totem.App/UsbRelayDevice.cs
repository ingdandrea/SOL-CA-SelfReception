using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace CA_Totem.App
{
    public static class UsbRelayDevice
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct usb_relay_device_info
        {
            public IntPtr next;                 // struct usb_relay_device_info*
            public IntPtr path;                 // char*   (ANSI)
            public IntPtr serial_number;        // wchar_t*
            public ushort type;                 // number of relays (device type)
        }

        private static class Native32
        {
            private const string Dll = "NativeLibraries/x86/usb_relay_device.dll";

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_init();

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_exit();

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr usb_relay_device_enumerate();

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern void usb_relay_device_free_enumerate(IntPtr info);

            // Apri da info*
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr usb_relay_device_open(IntPtr info);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr usb_relay_device_open_with_serial_number(
                [MarshalAs(UnmanagedType.LPWStr)] string serial, int len);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_device_close(IntPtr hDevice);

            // ==== notare EntryPoint con _channel ====
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_open_one_relay_channel")]
            public static extern int usb_relay_device_open_one_relay(IntPtr hDevice, int index);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_close_one_relay_channel")]
            public static extern int usb_relay_device_close_one_relay(IntPtr hDevice, int index);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_open_all_relay_channel")]
            public static extern int usb_relay_device_open_all_relay(IntPtr hDevice);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_close_all_relay_channel")]
            public static extern int usb_relay_device_close_all_relay(IntPtr hDevice);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_device_get_status(IntPtr hDevice, out int status);
        }

        private static class Native64
        {
            private const string Dll = "NativeLibraries/x64/usb_relay_device.dll";

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_init();

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_exit();

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr usb_relay_device_enumerate();

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern void usb_relay_device_free_enumerate(IntPtr info);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr usb_relay_device_open(IntPtr info);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern IntPtr usb_relay_device_open_with_serial_number(
                [MarshalAs(UnmanagedType.LPWStr)] string serial, int len);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_device_close(IntPtr hDevice);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_open_one_relay_channel")]
            public static extern int usb_relay_device_open_one_relay(IntPtr hDevice, int index);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_close_one_relay_channel")]
            public static extern int usb_relay_device_close_one_relay(IntPtr hDevice, int index);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_open_all_relay_channel")]
            public static extern int usb_relay_device_open_all_relay(IntPtr hDevice);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "usb_relay_device_close_all_relay_channel")]
            public static extern int usb_relay_device_close_all_relay(IntPtr hDevice);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            public static extern int usb_relay_device_get_status(IntPtr hDevice, out int status);
        }

        private static bool Is64 => Environment.Is64BitProcess;

        public static int Init() => Is64 ? Native64.usb_relay_init() : Native32.usb_relay_init();
        public static int Exit() => Is64 ? Native64.usb_relay_exit() : Native32.usb_relay_exit();
        public static IntPtr Enumerate() => Is64 ? Native64.usb_relay_device_enumerate() : Native32.usb_relay_device_enumerate();
        public static void FreeEnumerate(IntPtr info) { if (Is64) Native64.usb_relay_device_free_enumerate(info); else Native32.usb_relay_device_free_enumerate(info); }

        // Apri dal puntatore alla struct info (comodo se non vuoi usare il seriale)
        public static IntPtr OpenFromInfo(IntPtr info) => Is64 ? Native64.usb_relay_device_open(info) : Native32.usb_relay_device_open(info);

        public static IntPtr OpenWithSerial(string serial) =>
            Is64 ? Native64.usb_relay_device_open_with_serial_number(serial, serial.Length)
                 : Native32.usb_relay_device_open_with_serial_number(serial, serial.Length);

        public static int Close(IntPtr dev) => Is64 ? Native64.usb_relay_device_close(dev) : Native32.usb_relay_device_close(dev);

        public static int OpenRelay(IntPtr dev, int index /* 1-based */) =>
            Is64 ? Native64.usb_relay_device_open_one_relay(dev, index)
                 : Native32.usb_relay_device_open_one_relay(dev, index);

        public static int CloseRelay(IntPtr dev, int index /* 1-based */) =>
            Is64 ? Native64.usb_relay_device_close_one_relay(dev, index)
                 : Native32.usb_relay_device_close_one_relay(dev, index);

        public static int OpenAll(IntPtr dev) => Is64 ? Native64.usb_relay_device_open_all_relay(dev) : Native32.usb_relay_device_open_all_relay(dev);
        public static int CloseAll(IntPtr dev) => Is64 ? Native64.usb_relay_device_close_all_relay(dev) : Native32.usb_relay_device_close_all_relay(dev);

        public static int GetStatus(IntPtr dev, out int status) =>
            Is64 ? Native64.usb_relay_device_get_status(dev, out status)
                 : Native32.usb_relay_device_get_status(dev, out status);

        // Helpers per leggere le stringhe dalla struct di enumerate
        public static string? ReadAnsiString(IntPtr ptr) => ptr == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(ptr);
        public static string? ReadUnicodeString(IntPtr ptr) => ptr == IntPtr.Zero ? null : Marshal.PtrToStringUni(ptr);

    }

}
