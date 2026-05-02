using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using static CA_Totem.App.Reader.ProtocolConstants;

namespace CA_Totem.App.Reader
{
    public static class ProtocolHelper
    {
        /// <summary>
        /// Crea messaggio completo pronto per invio seriale.
        /// payload = STX + command + [data] + ETX (senza escape, raw)
        ///
        /// Procedura (da docx):
        /// 1. Componi SOH + address + payload (STX...ETX)
        /// 2. Applica escape a tutti i byte dopo SOH
        /// 3. Calcola XOR8 sul buffer escaped (SOH incluso)
        /// 4. Applica incremento XOR8 se coincide con SOH/CR/EOT
        /// 5. Accoda XOR8 + EOT
        /// </summary>
        public static byte[] EncodeMessage(byte address, byte[] payload)
        {
            // Step 1: Componi buffer raw: SOH + address + payload
            var raw = new List<byte>(2 + payload.Length);
            raw.Add(SOH);
            raw.Add(address);
            raw.AddRange(payload);

            // Step 2: Applica escape a tutti i byte dopo SOH (da indice 1 in poi)
            var escaped = new List<byte>(raw.Count + 10);
            escaped.Add(SOH);
            for (int i = 1; i < raw.Count; i++)
            {
                byte b = raw[i];
                if (b == SOH || b == CR || b == EOT || b == ESC)
                {
                    escaped.Add(ESC);
                    escaped.Add((byte)(b | 0x20));
                }
                else
                {
                    escaped.Add(b);
                }
            }

            // Step 3-4: Calcola XOR8 su tutto il buffer escaped
            byte xor8 = CalculateXor8(escaped, 0, escaped.Count);

            // Step 5: Accoda XOR8 + EOT
            escaped.Add(xor8);
            escaped.Add(EOT);

            return escaped.ToArray();
        }

        /// <summary>
        /// Decodifica un messaggio ricevuto dalla seriale.
        /// Ritorna il payload pulito (da STX a ETX inclusi, senza escape)
        /// oppure null se XOR8 non valido.
        ///
        /// Procedura (da docx):
        /// 1. Trova EOT per determinare lunghezza
        /// 2. Calcola XOR8 su tutto escludendo gli ultimi 2 byte (XOR8 + EOT)
        /// 3. Confronta con penultimo byte (XOR8 ricevuto)
        /// 4. Rimuovi escape sequences
        /// 5. Ritorna payload (dal byte dopo address fino a fine, escluso XOR8)
        /// </summary>
        public static byte[]? DecodeMessage(byte[] rawMessage)
        {
            if (rawMessage == null || rawMessage.Length < 7)
                return null;

            int eotIndex = Array.IndexOf(rawMessage, EOT);
            if (eotIndex < 0)
                return null;

            int len = eotIndex; // bytes [0..len-1] (exclude EOT)
            if (len < 6)
                return null;

            int xorIndex = len - 1; // last byte before EOT
            int etxIndex = len - 2; // byte before XOR

            // XOR8 from SOH(0) to ETX included => [0..etxIndex]
            byte calculatedXor = CalculateXor8(rawMessage, 0, rawMessage.Length - 2);

            if (calculatedXor != rawMessage[xorIndex])
                return null;

            // Copy (exclude EOT) then unescape in-place on the copy
            var buf = new List<byte>(len);
            for (int i = 0; i < len; i++)
                buf.Add(rawMessage[i]);

            // Remove ESC and AND 0xDF to the following byte (exclude SOH and XOR8)
            for (int idx = 1; idx < buf.Count - 1; idx++)
            {
                if (buf[idx] == ESC)
                {
                    buf.RemoveAt(idx);          // remove ESC
                    if (idx >= buf.Count - 1)   // no byte to fix, or we reached XOR8
                        return null;

                    buf[idx] = (byte)(buf[idx] & 0xDF);
                }
            }

            // Minimal structure: SOH, addr, STX, ... , ETX, XOR
            if (buf.Count < 6)
                return null;

            if (buf[0] != SOH)
                return null;

            if (buf[2] != STX)
                return null;

            int newXorIndex = buf.Count - 1;
            int newEtxIndex = buf.Count - 2;
            if (buf[newEtxIndex] != ETX)
                return null;

            // Return only "real payload": bytes between STX and ETX (excluded)
            int payloadStart = 3;
            int payloadLen = newEtxIndex - payloadStart;
            if (payloadLen < 0)
                return null;

            var payload = new byte[payloadLen];
            for (int i = 0; i < payloadLen; i++)
                payload[i] = buf[payloadStart + i];

            return payload;
        }

        /// <summary>
        /// Estrae l'indirizzo dello slave dal messaggio raw (con escape).
        /// </summary>
        public static byte ExtractAddress(byte[] rawMessage)
        {
            if (rawMessage.Length < 2) return 0;
            // L'address è il byte dopo SOH, potrebbe essere escaped
            if (rawMessage[1] == ESC && rawMessage.Length > 2)
                return (byte)(rawMessage[2] & 0xDF);
            return rawMessage[1];
        }

        /// <summary>
        /// Calcola XOR8 con regola di incremento per caratteri speciali.
        /// XOR di tutti i byte nel range, poi se risultato == SOH/CR/EOT, incrementa.
        /// </summary>
        public static byte CalculateXor8(byte[] buffer, int startIndex, int length)
        {
            byte crc = 0;
            for (int i = startIndex; i < startIndex + length; i++)
                crc ^= buffer[i];

            if (crc == SOH || crc == CR || crc == EOT)
                crc++;

            return crc;
        }

        /// <summary>
        /// Overload per List<byte>
        /// </summary>
        public static byte CalculateXor8(List<byte> buffer, int startIndex, int length)
        {
            byte crc = 0;
            for (int i = startIndex; i < startIndex + length; i++)
                crc ^= buffer[i];

            if (crc == SOH || crc == CR || crc == EOT)
                crc++;

            return crc;
        }

        private static readonly Regex _paramRegex = new(
                    @"^\s*\[(?<idx>\d+)\]\s*(?<name>[^:]+?)\s*:\s*(?<val>-?\d+)\s*\(\s*(?<min>-?\d+)\s*,\s*(?<max>-?\d+)\s*,\s*(?<def>-?\d+)\s*,\s*(?<mode>[RW])\s*\)\s*$",
                    RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static SL01_Parameter? ParseParameterString(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return null;

            // Se arriva con \r a fine riga
            line = line.Trim();

            var m = _paramRegex.Match(line);
            if (!m.Success)
                return null;

            int ParseInt(string s) => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);

            var val = ParseInt(m.Groups["val"].Value);
            return new SL01_Parameter
            {
                Index = ParseInt(m.Groups["idx"].Value),
                Name = m.Groups["name"].Value.Trim(),
                Value = val,
                OriginalValue = val,
                MinValue = ParseInt(m.Groups["min"].Value),
                MaxValue = ParseInt(m.Groups["max"].Value),
                DefaultValue = ParseInt(m.Groups["def"].Value),
                IsReadOnly = m.Groups["mode"].Value == "R"
            };
        }

        public static SL01_Parameter? ParseParameterFromBytes(byte[] data)
        {
            if (data == null || data.Length != 22)
                return null;

            try
            {
                // byte 0: Id
                int id = data[0];

                // byte 1..12: Name (ASCII, null-terminated o space-padded)
                string name = ReadAsciiName(data, 1, 12);

                // byte 13..14: Value
                ushort value = ReadInt16BE(data, 13);

                // byte 15..16: Min
                ushort min = ReadInt16BE(data, 15);

                // byte 17..18: Max
                ushort max = ReadInt16BE(data, 17);

                // byte 19..20: Default
                ushort def = ReadInt16BE(data, 19);

                // byte 21: Mode (0x52 = 'R', 0x57 = 'W')
                bool isReadOnly = data[21] == 0x52; // 'R'

                return new SL01_Parameter
                {
                    Index = id,
                    Name = name,
                    Value = value,
                    OriginalValue = value,
                    MinValue = min,
                    MaxValue = max,
                    DefaultValue = def,
                    IsReadOnly = isReadOnly
                };
            }
            catch
            {
                return null;
            }
        }

        private static string ReadAsciiName(byte[] data, int offset, int length)
        {
            int end = offset;
            int max = offset + length;

            // ferma a 0x00 se presente
            while (end < max && data[end] != 0x00)
                end++;

            var name = Encoding.ASCII.GetString(data, offset, end - offset);
            return name.Trim(); // toglie padding spazi
        }

        private static ushort ReadInt16BE(byte[] data, int offset)
        {
            // big-endian: hi, lo
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

    }
}
