#if !LIB
using System;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;

namespace MissionPlanner.Utilities
{
    /// <summary>A position to report to a caster.</summary>
    public class NtripPosition
    {
        public double Lat;
        public double Lng;

        /// <summary>Metres above mean sea level.</summary>
        public double Alt;

        /// <summary>NMEA fix quality: 1 GPS, 2 DGPS, 4 RTK fixed, 5 RTK float.</summary>
        public int Quality = 1;

        public int Sats = 10;
        public double Hdop = 1;
    }

    public enum NtripFailure
    {
        /// <summary>The caster could not be reached, or the connection to it broke.</summary>
        Network,

        /// <summary>The caster turned the user name or password down.</summary>
        Login,

        /// <summary>The caster does not have the mount point.</summary>
        MountPoint,

        /// <summary>The caster answered, but not with a data stream.</summary>
        Answer
    }

    /// <summary>A failure talking to a caster. The message is written to be shown as it is.</summary>
    public class NtripException : Exception
    {
        public NtripFailure Failure { get; }

        public NtripException(NtripFailure failure, string message, Exception inner = null) : base(message, inner)
        {
            Failure = failure;
        }
    }

    /// <summary>The GGA sentence that tells a caster where the rover is.</summary>
    public static class NtripGga
    {
        public static string Build(NtripPosition position, DateTime utc)
        {
            var hdop = position.Hdop;
            if (double.IsNaN(hdop) || double.IsInfinity(hdop) || hdop <= 0)
                hdop = 1;

            var alt = position.Alt;
            if (double.IsNaN(alt) || double.IsInfinity(alt))
                alt = 0;

            var body = string.Format(CultureInfo.InvariantCulture,
                "GPGGA,{0:HHmmss.ff},{1},{2},{3},{4},{5},{6:00},{7:0.0},{8:0.0},M,0.0,M,,",
                utc,
                DegreesMinutes(position.Lat, 2), position.Lat < 0 ? "S" : "N",
                DegreesMinutes(position.Lng, 3), position.Lng < 0 ? "W" : "E",
                position.Quality,
                Math.Max(0, Math.Min(99, position.Sats)),
                Math.Min(99.9, hdop),
                alt);

            var checksum = 0;
            foreach (var c in body)
                checksum ^= (byte) c;

            return "$" + body + "*" + checksum.ToString("X2", CultureInfo.InvariantCulture);
        }

        /// <summary>Decimal degrees as NMEA writes them, ddmm.mmmm, without the sign.</summary>
        public static string DegreesMinutes(double degrees, int degreeDigits)
        {
            var abs = Math.Abs(degrees);
            var whole = Math.Floor(abs);
            var minutes = Math.Round((abs - whole) * 60, 4);
            if (minutes >= 60)
            {
                whole += 1;
                minutes = 0;
            }

            return whole.ToString(new string('0', degreeDigits), CultureInfo.InvariantCulture) +
                   minutes.ToString("00.0000", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// One connection to a caster: connect, send one request, read the answer's headers, then read the data
    /// that follows. Chunked (NTRIP version 2) streams come out of Read with the chunk framing removed.
    /// Close it from any thread to end a call that is waiting.
    /// </summary>
    public sealed class NtripConnection : IDisposable
    {
        public const string UserAgent = "NTRIP MissionPlanner/1.0";

        private readonly TcpClient client;
        private readonly string host;
        private readonly int port;
        private Stream stream;

        private bool chunked;
        private int chunkLeft;
        private int sizeValue;
        private int sizeDigits;
        private bool sizeExtension;
        private byte[] raw;

        /// <summary>The first line of the caster's answer, such as "ICY 200 OK".</summary>
        public string StatusLine { get; private set; } = "";

        /// <summary>The number in the status line, or 0 when it has none.</summary>
        public int StatusCode { get; private set; }

        /// <summary>The answer is the caster's list of mount points, not a data stream.</summary>
        public bool IsSourceTable { get; private set; }

        /// <summary>The caster has ended the stream.</summary>
        public bool Closed { get; private set; }

        private string Where
        {
            get { return host + ":" + port.ToString(CultureInfo.InvariantCulture); }
        }

        /// <summary>Nothing is sent until Connect; having the object first lets another thread close it at any point.</summary>
        public NtripConnection(string host, int port)
        {
            this.host = (host ?? "").Trim();
            this.port = port;
            client = new TcpClient();
        }

        /// <summary>A connection that is already made. Closes it again when making it fails.</summary>
        public static NtripConnection Open(string host, int port, bool tls, int timeoutMs, WaitHandle cancel = null)
        {
            var connection = new NtripConnection(host, port);
            try
            {
                connection.Connect(tls, timeoutMs, cancel);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Connects, with TLS when asked. Throws NtripException when the caster can't be reached in time, and
        /// OperationCanceledException when <paramref name="cancel"/> is set first.
        /// </summary>
        public void Connect(bool tls, int timeoutMs, WaitHandle cancel = null)
        {
            try
            {
                var pending = client.BeginConnect(host, port, null, null);
                var handles = cancel == null
                    ? new[] { pending.AsyncWaitHandle }
                    : new[] { pending.AsyncWaitHandle, cancel };

                var signalled = WaitHandle.WaitAny(handles, timeoutMs);
                if (signalled == 1)
                    throw new OperationCanceledException();
                if (signalled != 0)
                    throw new NtripException(NtripFailure.Network, "No answer from " + Where + ".");

                client.EndConnect(pending);

                client.NoDelay = true;
                client.ReceiveTimeout = timeoutMs;
                client.SendTimeout = timeoutMs;
                KeepAlive(client.Client);

                Stream opened = client.GetStream();
                if (tls)
                {
                    var ssl = new SslStream(opened, false);
                    ssl.AuthenticateAsClient(host);
                    opened = ssl;
                }

                stream = opened;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw Translate(ex);
            }
        }

        /// <summary>Has the system notice a dead connection in seconds, not hours.</summary>
        private static void KeepAlive(Socket socket)
        {
            try
            {
                var values = new byte[12];
                BitConverter.GetBytes(1u).CopyTo(values, 0);
                BitConverter.GetBytes(15000u).CopyTo(values, 4);
                BitConverter.GetBytes(5000u).CopyTo(values, 8);
                socket.IOControl(IOControlCode.KeepAliveValues, values, null);
            }
            catch
            {
                // only Windows has this; elsewhere the stall check in the service covers it
            }
        }

        /// <summary>
        /// Asks for a mount point, or for the caster's source table when the mount point is empty, and reads
        /// the answer as far as the place where the data starts. Throws NtripException when no answer comes;
        /// what the answer says is left for the caller to read from StatusCode and IsSourceTable.
        /// </summary>
        /// <param name="gga">The rover's position as a GGA sentence, or null when it is not known.</param>
        public void Request(string mountPoint, string username, string password, bool version1, string gga,
            int timeoutMs)
        {
            try
            {
                client.ReceiveTimeout = timeoutMs;
                client.SendTimeout = timeoutMs;

                var bytes = Encoding.ASCII.GetBytes(BuildRequest(host, port, mountPoint, username, password,
                    version1, gga));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();

                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                var line = ReadLine(deadline);
                if (line == null)
                    throw new NtripException(NtripFailure.Answer,
                        "The caster closed the connection without answering.");

                StatusLine = line;
                var words = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                int code;
                if (words.Length > 1 && int.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out code))
                    StatusCode = code;

                if (line.StartsWith("SOURCETABLE", StringComparison.OrdinalIgnoreCase))
                {
                    IsSourceTable = true;
                }
                else if (line.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
                {
                    // an NTRIP version 2 answer has headers, then an empty line, then the data
                    for (var i = 0; i < 100; i++)
                    {
                        var header = ReadLine(deadline);
                        if (string.IsNullOrEmpty(header))
                            break;

                        var colon = header.IndexOf(':');
                        if (colon < 0)
                            continue;

                        var name = header.Substring(0, colon).Trim();
                        var value = header.Substring(colon + 1).Trim();
                        if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                            chunked = value.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
                        else if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                            IsSourceTable = value.IndexOf("sourcetable", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }

                // from here on Poll does the waiting, so a read has no time limit of its own
                client.ReceiveTimeout = 0;
            }
            catch (Exception ex)
            {
                throw Translate(ex);
            }
        }

        /// <summary>The text of a request. Version 1 is the plain form every caster takes.</summary>
        public static string BuildRequest(string host, int port, string mountPoint, string username,
            string password, bool version1, string gga)
        {
            var request = new StringBuilder();
            request.Append("GET /").Append(EscapePath(mountPoint)).Append(version1 ? " HTTP/1.0\r\n" : " HTTP/1.1\r\n");

            if (!version1)
            {
                request.Append("Host: ").Append(host).Append(':').Append(port.ToString(CultureInfo.InvariantCulture))
                    .Append("\r\n");
                request.Append("Ntrip-Version: Ntrip/2.0\r\n");
            }

            request.Append("User-Agent: ").Append(UserAgent).Append("\r\n");

            if (!string.IsNullOrEmpty(username))
            {
                request.Append("Authorization: Basic ")
                    .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + (password ?? ""))))
                    .Append("\r\n");
            }

            if (!version1 && !string.IsNullOrEmpty(gga))
                request.Append("Ntrip-GGA: ").Append(gga).Append("\r\n");

            request.Append("Connection: close\r\n\r\n");
            return request.ToString();
        }

        /// <summary>A mount point as it goes in the request line: only what a URL can't carry is escaped.</summary>
        public static string EscapePath(string mountPoint)
        {
            var text = (mountPoint ?? "").Trim().TrimStart('/');
            var escaped = new StringBuilder();

            foreach (var b in Encoding.UTF8.GetBytes(text))
            {
                var c = (char) b;
                if (c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' ||
                    "-._~!$&'()*+,;=:@".IndexOf(c) >= 0)
                    escaped.Append(c);
                else
                    escaped.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }

            return escaped.ToString();
        }

        /// <summary>One line of the answer without its line end, or null when the caster closed before sending any of it.</summary>
        private string ReadLine(DateTime deadline)
        {
            var line = new StringBuilder();
            var one = new byte[1];

            while (line.Length < 4096)
            {
                if (DateTime.UtcNow > deadline)
                    throw new NtripException(NtripFailure.Network, "No answer from " + Where + ".");

                int read;
                try
                {
                    read = stream.Read(one, 0, 1);
                }
                catch (IOException) when (DateTime.UtcNow.AddMilliseconds(100) > deadline)
                {
                    // the read gave up waiting; how that is reported differs between Windows and Mono
                    throw new NtripException(NtripFailure.Network, "No answer from " + Where + ".");
                }

                if (read <= 0)
                    return line.Length == 0 ? null : line.ToString();

                if (one[0] == '\n')
                    break;
                if (one[0] != '\r')
                    line.Append((char) one[0]);
            }

            return line.ToString();
        }

        /// <summary>Waits for data, or for the caster to close, for up to this long. True means Read will not wait.</summary>
        public bool Poll(int milliseconds)
        {
            return client.Client.Poll(milliseconds * 1000, SelectMode.SelectRead);
        }

        /// <summary>
        /// Reads what has arrived, waiting if nothing has. Returns how many bytes of data it put in the
        /// buffer; that can be none, and Closed says whether that is because the stream has ended. Give it a
        /// buffer of 16 kB or more, so that one call takes all of a TLS record.
        /// </summary>
        public int Read(byte[] buffer, int offset, int count)
        {
            if (Closed)
                return 0;

            try
            {
                if (!chunked)
                {
                    var read = stream.Read(buffer, offset, count);
                    if (read <= 0)
                        Closed = true;
                    return Math.Max(read, 0);
                }

                if (raw == null || raw.Length < count)
                    raw = new byte[count];

                var got = stream.Read(raw, 0, count);
                if (got <= 0)
                {
                    Closed = true;
                    return 0;
                }

                return Unchunk(raw, got, buffer, offset);
            }
            catch (Exception ex)
            {
                throw Translate(ex);
            }
        }

        /// <summary>
        /// Takes the chunk sizes out of a chunked stream. A stream that turns out not to be chunked, whatever
        /// its header said, is passed through as it is from the point where that shows.
        /// </summary>
        private int Unchunk(byte[] input, int length, byte[] output, int offset)
        {
            var written = 0;
            var i = 0;

            while (i < length)
            {
                if (!chunked)
                {
                    Buffer.BlockCopy(input, i, output, offset + written, length - i);
                    written += length - i;
                    break;
                }

                if (chunkLeft > 0)
                {
                    var take = Math.Min(chunkLeft, length - i);
                    Buffer.BlockCopy(input, i, output, offset + written, take);
                    written += take;
                    i += take;
                    chunkLeft -= take;
                    continue;
                }

                // between chunks: a size in hex, perhaps an extension after ';', and a line end
                var b = input[i];
                if (b == '\n')
                {
                    i++;
                    if (sizeDigits > 0)
                    {
                        if (sizeValue == 0)
                        {
                            Closed = true;
                            break;
                        }

                        chunkLeft = sizeValue;
                    }

                    sizeValue = 0;
                    sizeDigits = 0;
                    sizeExtension = false;
                }
                else if (b == '\r' || b == ' ' || b == '\t' || sizeExtension)
                {
                    i++;
                }
                else if (b == ';')
                {
                    sizeExtension = true;
                    i++;
                }
                else
                {
                    var digit = b >= '0' && b <= '9' ? b - '0'
                        : b >= 'a' && b <= 'f' ? b - 'a' + 10
                        : b >= 'A' && b <= 'F' ? b - 'A' + 10
                        : -1;

                    if (digit < 0 || sizeDigits >= 6)
                    {
                        chunked = false;
                        continue;
                    }

                    sizeValue = sizeValue * 16 + digit;
                    sizeDigits++;
                    i++;
                }
            }

            return written;
        }

        /// <summary>Sends a line to the caster, which is how it is told the rover's position.</summary>
        public void WriteLine(string line)
        {
            try
            {
                var bytes = Encoding.ASCII.GetBytes(line + "\r\n");
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            catch (Exception ex)
            {
                throw Translate(ex);
            }
        }

        /// <summary>Closes the socket, which also ends any call on another thread that is waiting on it.</summary>
        public void Dispose()
        {
            try
            {
                client.Close();
            }
            catch
            {
                // nothing useful can be done about a close that fails
            }
        }

        /// <summary>Any failure as an NtripException with a message to show.</summary>
        private NtripException Translate(Exception ex)
        {
            var known = ex as NtripException;
            if (known != null)
                return known;

            var socket = ex as SocketException ?? ex.InnerException as SocketException;
            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                    case SocketError.TryAgain:
                        return new NtripException(NtripFailure.Network,
                            "Can't find " + host + ". Check the address and the internet connection.", ex);
                    case SocketError.ConnectionRefused:
                        return new NtripException(NtripFailure.Network,
                            Where + " refused the connection. Check the address and the port.", ex);
                    case SocketError.TimedOut:
                    case SocketError.WouldBlock:
                        return new NtripException(NtripFailure.Network, "No answer from " + Where + ".", ex);
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable:
                    case SocketError.NetworkDown:
                        return new NtripException(NtripFailure.Network,
                            "Can't reach " + Where + ". Check the internet connection.", ex);
                }
            }

            if (ex is AuthenticationException)
                return new NtripException(NtripFailure.Network, "The secure connection to " + Where + " failed.", ex);

            return new NtripException(NtripFailure.Network, "Lost the connection to " + Where + ".", ex);
        }
    }
}
#endif
