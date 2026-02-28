using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CA_Totem.App
{
    public sealed class RelayManager : IDisposable
    {
        private readonly object _sync = new();
        private IntPtr _dev = IntPtr.Zero;
        //private string _serial; // opzionale: memorizza dopo la prima enumerate
        private bool _initialized;

        public void Start()
        {
            lock (_sync)
            {
                if (_initialized)
                    return;

                Check(UsbRelayDevice.Init(), "usb_relay_init");

                OpenOrReconnect();

                _initialized = true;
            }
        }

        public void Toggle(int ch, bool on)
        {
            lock (_sync)
            {
                EnsureReady();

                int rc = on ? UsbRelayDevice.OpenRelay(_dev, ch)
                            : UsbRelayDevice.CloseRelay(_dev, ch);
                if (rc != 0)
                {
                    // tenta un reconnect una volta
                    OpenOrReconnect();
                    rc = on ? UsbRelayDevice.OpenRelay(_dev, ch)
                            : UsbRelayDevice.CloseRelay(_dev, ch);
                    Check(rc, on ? "open_one" : "close_one");
                }
            }
        }

        private void OpenOrReconnect()
        {
            // Se conosci il serial, prova direttamente:
            // _dev = UsbRelayDevice.OpenWithSerial(_serial);

            // Altrimenti enumera:
            IntPtr head = IntPtr.Zero;
            try
            {
                head = UsbRelayDevice.Enumerate();
                if (head == IntPtr.Zero)
                    throw new InvalidOperationException("Nessun device trovato.");

                _dev = UsbRelayDevice.OpenFromInfo(head);

                if (_dev == IntPtr.Zero)
                    throw new InvalidOperationException("OpenFromInfo failed.");

                // (opzionale) estrai e salva il serial alla prima volta
                // var info = Marshal.PtrToStructure<UsbRelayDevice.usb_relay_device_info>(head);
                // _serial = UsbRelayDevice.ReadUnicodeString(info.serial_number);
            }
            finally
            {
                if (head != IntPtr.Zero)
                    UsbRelayDevice.FreeEnumerate(head);
            }
        }

        private void EnsureReady()
        {
            if (!_initialized)
                throw new InvalidOperationException("Controller non avviato.");

            if (_dev == IntPtr.Zero)
                OpenOrReconnect();
        }

        private static void Check(int rc, string op)
        {
            if (rc != 0)
                throw new InvalidOperationException($"{op} failed: {rc}");
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_dev != IntPtr.Zero)
                {
                    try { UsbRelayDevice.Close(_dev); } catch { }
                    _dev = IntPtr.Zero;
                }
                if (_initialized)
                {
                    try { UsbRelayDevice.Exit(); } catch { }
                    _initialized = false;
                }
            }
        }
    }
}
