using System.IO.Ports;
using Microsoft.Extensions.Logging;
using static CA_Totem.App.Reader.ProtocolConstants;

namespace CA_Totem.App.Reader
{
    public class SL01_SerialConnector : IDisposable
    {
        private SerialPort? _serialPort;
        private readonly ILogger _logger;

        public string PortName { get; }
        public int BaudRate { get; }
        public byte DeviceAddress { get; set; }
        public bool IsConnected => _serialPort?.IsOpen == true;

        private const int DefaultReadTimeout = 1000;
        private const int DefaultWriteTimeout = 1000;

        public SL01_SerialConnector(string portName, int baudRate, byte deviceAddress, ILogger logger)
        {
            PortName = portName;
            BaudRate = baudRate;
            DeviceAddress = deviceAddress;
            _logger = logger;
        }

        public SL01_ConnectionResult Connect()
        {
            try
            {
                if (IsConnected)
                    return SL01_ConnectionResult.Ok();

                _serialPort = new SerialPort(PortName, BaudRate, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = DefaultReadTimeout,
                    WriteTimeout = DefaultWriteTimeout,
                    DtrEnable = true,
                    RtsEnable = true
                };

                _serialPort.Open();
                _serialPort.DiscardInBuffer();
                _serialPort.DiscardOutBuffer();

                _logger.LogInformation("Connesso a {Port} a {Baud} baud, indirizzo {Address}",
                    PortName, BaudRate, DeviceAddress);

                return SL01_ConnectionResult.Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Errore connessione a {Port}", PortName);
                return SL01_ConnectionResult.Fail($"Impossibile aprire {PortName}: {ex.Message}", ex);
            }
        }

        public SL01_ConnectionResult Disconnect()
        {
            try
            {
                if (_serialPort?.IsOpen == true)
                {
                    _serialPort.Close();
                    _logger.LogInformation("Disconnesso da {Port}", PortName);
                }
                return SL01_ConnectionResult.Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Errore disconnessione da {Port}", PortName);
                return SL01_ConnectionResult.Fail($"Errore chiusura {PortName}: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Restituisce la porta seriale interna per uso XMODEM.
        /// </summary>
        public SerialPort? GetInnerPort() => _serialPort;

        public SL01_CommandResult GetFirmwareVersion()
        {
            return SendCommand(CMD_GET_FW_VERSION);
        }

        public SL01_CommandResult GetParametersList()
        {
            return SendCommand(CMD_GET_PARAMS_RAW);
        }

        public SL01_CommandResult WriteParameter(byte[] payload)
        {
            return SendCommand(CMD_WRITE_PARAM, payload);
        }

        public SL01_CommandResult SaveParameters()
        {
            return SendCommand(CMD_SAVE_PARAMS);
        }

        public SL01_CommandResult ResetParameters()
        {
            return SendCommand(CMD_RESET_PARAMS);
        }

        public SL01_CommandResult RebootDevice()
        {
            return SendCommand(CMD_REBOOT);
        }

        public SL01_CommandResult StartFirmwareUpdate()
        {
            return SendCommand(CMD_UPDATE_FW);
        }

        /// <summary>
        /// Interroga il device per la presenza di una tessera (CMD 0x05).
        /// Risposta: [CMD, ACK, cardType, b0..bN] se tessera presente; [CMD, ACK] se assente.
        /// </summary>
        public SL01_CommandResult ReadCard()
        {
            return SendCommand(CMD_READ);
        }

        /// <summary>
        /// Conferma la lettura al device (CMD 0x08).
        /// beepType: 0x00 = beep OK, 0x01 = beep errore, 0x02 = silenzio.
        /// </summary>
        public SL01_CommandResult ConfirmRead(byte beepType = 0x00)
        {
            return SendCommand(CMD_READ_CONFIRM, new byte[] { beepType });
        }

        private SL01_CommandResult SendCommand(byte commandCode, byte[]? data = null)
        {
            if (!IsConnected)
                return SL01_CommandResult.Fail(SL01_ErrorType.NotConnected, "Non connesso");

            try
            {
                // Costruisci payload: STX + command + [data] + ETX
                var payload = new List<byte> { STX, commandCode };
                if (data != null)
                    payload.AddRange(data);
                payload.Add(ETX);

                // Encoding completo con escape + XOR8
                var frame = ProtocolHelper.EncodeMessage(DeviceAddress, payload.ToArray());

                _logger.LogInformation("TX [{Cmd}]: {Hex}", $"0x{commandCode:X2}", BitConverter.ToString(frame));

                _serialPort!.DiscardInBuffer();
                _serialPort.Write(frame, 0, frame.Length);

                // Leggi risposta
                var response = ReadResponse();
                if (response == null)
                    return SL01_CommandResult.Fail(SL01_ErrorType.Timeout, "Timeout in attesa risposta");

                _logger.LogInformation("RX [{Cmd}]: {Hex}", $"0x{commandCode:X2}", BitConverter.ToString(response));

                // Decodifica
                var decoded = ProtocolHelper.DecodeMessage(response);
                if (decoded == null)
                {
                    _logger.LogWarning("RX decode FAIL: XOR8 non valido (raw: {Hex})", BitConverter.ToString(response));
                    return SL01_CommandResult.Fail(SL01_ErrorType.XorMismatch, "XOR8 non valido nella risposta");
                }

                _logger.LogInformation("RX decoded [{Cmd}]: {Hex} ({Len} bytes)", $"0x{commandCode:X2}", BitConverter.ToString(decoded), decoded.Length);

                if (decoded.Length < 2)
                    return SL01_CommandResult.Fail(SL01_ErrorType.XorMismatch, "Risposta non valida");

                if (decoded[0] != commandCode)
                {
                    _logger.LogWarning("RX mismatch: atteso 0x{Expected:X2}, ricevuto 0x{Received:X2}", commandCode, decoded[0]);
                    return SL01_CommandResult.Fail(SL01_ErrorType.Nak, $"Mismatch ricevuto per comando 0x{commandCode:X2}", decoded);
                }

                if (decoded[1] == NAK)
                    return SL01_CommandResult.Fail(SL01_ErrorType.Nak, $"NAK ricevuto per comando 0x{commandCode:X2}", decoded);

                if (decoded[1] != ACK)
                    return SL01_CommandResult.Fail(SL01_ErrorType.Nak, $"Errore ACK/NAK ricevuto per comando 0x{commandCode:X2}", decoded);

                return SL01_CommandResult.Ok(decoded);

                //Elimina i primi due
                //var innerPayload = new byte[decoded.Length - 2];
                //Buffer.BlockCopy(decoded, 2, innerPayload, 0, innerPayload.Length);
                //return SL01_CommandResult.Ok(innerPayload);

            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timeout comando 0x{Cmd:X2}", commandCode);
                return SL01_CommandResult.Fail(SL01_ErrorType.Timeout, "Timeout comunicazione");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Errore invio comando 0x{Cmd:X2}", commandCode);
                return SL01_CommandResult.Fail(SL01_ErrorType.IoError, ex.Message, ex);
            }
        }

        /// <summary>
        /// Legge una risposta completa dalla seriale (da SOH fino a EOT incluso).
        /// </summary>
        private byte[]? ReadResponse()
        {
            var buffer = new List<byte>();
            bool foundSoh = false;

            try
            {
                while (true)
                {
                    int b = _serialPort!.ReadByte();
                    if (b == -1)
                        return null;

                    byte bVal = (byte)b;

                    if (!foundSoh)
                    {
                        if (bVal == SOH)
                        {
                            foundSoh = true;
                            buffer.Add(bVal);
                        }
                        // Ignora byte prima di SOH
                        continue;
                    }

                    buffer.Add(bVal);

                    if (bVal == EOT)
                        return buffer.ToArray();
                }
            }
            catch (TimeoutException)
            {
                if (buffer.Count > 0)
                    _logger.LogWarning("Timeout con buffer parziale: {Hex}", BitConverter.ToString(buffer.ToArray()));
                return null;
            }
        }

        public void Dispose()
        {
            if (_serialPort?.IsOpen == true)
            {
                try { _serialPort.Close(); } catch { }
            }
            _serialPort?.Dispose();
        }
    }
}
