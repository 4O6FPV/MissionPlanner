#if !LIB
using System;

namespace MissionPlanner.Utilities
{
    /// <summary>
    /// Cuts a byte stream into RTCM 3 messages and hands on only those whose checksum is right, so nothing
    /// else a caster sends (HTTP headers, another format, a damaged message) reaches the vehicle.
    /// </summary>
    public class NtripRtcmFramer
    {
        private const byte Preamble = 0xD3;

        /// <summary>Three header bytes, up to 1023 of payload, three of checksum.</summary>
        public const int MaxFrame = 3 + 1023 + 3;

        private static readonly uint[] CrcTable = BuildCrcTable();

        private readonly byte[] frame = new byte[MaxFrame];
        private byte[] buffer = new byte[4096];
        private int used;

        /// <summary>Bytes passed over because they were not part of a good message.</summary>
        public long SkippedBytes { get; private set; }

        /// <summary>
        /// Takes the next bytes of the stream and calls <paramref name="onMessage"/> with (frame, length,
        /// message number) for each complete message. The frame array is reused, so copy what must be kept.
        /// </summary>
        public void Feed(byte[] data, int offset, int length, Action<byte[], int, int> onMessage)
        {
            if (length <= 0)
                return;

            if (used + length > buffer.Length)
                Array.Resize(ref buffer, Math.Max(buffer.Length * 2, used + length));
            Buffer.BlockCopy(data, offset, buffer, used, length);
            used += length;

            var pos = 0;
            while (true)
            {
                while (pos < used && buffer[pos] != Preamble)
                {
                    pos++;
                    SkippedBytes++;
                }

                if (used - pos < 3)
                    break;

                // six reserved bits, then a ten bit payload length
                var total = 3 + (((buffer[pos + 1] & 0x03) << 8) | buffer[pos + 2]) + 3;
                if (used - pos < total)
                    break;

                var sent = (uint) ((buffer[pos + total - 3] << 16) | (buffer[pos + total - 2] << 8) |
                                   buffer[pos + total - 1]);
                if (Crc24Q(buffer, pos, total - 3) == sent)
                {
                    // the message number is the first twelve bits of the payload
                    if (total >= 3 + 2 + 3)
                    {
                        Buffer.BlockCopy(buffer, pos, frame, 0, total);
                        onMessage(frame, total, (frame[3] << 4) | (frame[4] >> 4));
                    }

                    pos += total;
                }
                else
                {
                    // not a message after all: look for the next start one byte on
                    pos++;
                    SkippedBytes++;
                }
            }

            if (pos > 0)
            {
                Buffer.BlockCopy(buffer, pos, buffer, 0, used - pos);
                used -= pos;
            }
        }

        public void Reset()
        {
            used = 0;
        }

        /// <summary>CRC-24Q, the checksum RTCM 3 uses.</summary>
        public static uint Crc24Q(byte[] data, int offset, int length)
        {
            uint crc = 0;
            for (var i = 0; i < length; i++)
                crc = ((crc << 8) & 0xFFFFFF) ^ CrcTable[((crc >> 16) ^ data[offset + i]) & 0xFF];
            return crc;
        }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var crc = i << 16;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc <<= 1;
                    if ((crc & 0x1000000) != 0)
                        crc ^= 0x1864CFB;
                }

                table[i] = crc & 0xFFFFFF;
            }

            return table;
        }
    }
}
#endif
