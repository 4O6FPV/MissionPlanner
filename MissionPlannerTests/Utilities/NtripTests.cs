using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace MissionPlanner.Utilities.Tests
{
    /// <summary>
    /// The built-in NTRIP client: saved presets, the caster's mount point list, RTCM framing, the requests
    /// it sends, and the service run against a caster on this machine.
    /// </summary>
    [TestClass]
    public class NtripTests
    {
        // ---- helpers ----

        /// <summary>An RTCM 3 message of this type and payload length, with the checksum the existing decoder uses.</summary>
        private static byte[] Frame(int type, int payloadLength = 20, byte fill = 0x5A)
        {
            var frame = new byte[3 + payloadLength + 3];
            frame[0] = 0xD3;
            frame[1] = (byte) (payloadLength >> 8);
            frame[2] = (byte) payloadLength;
            for (var i = 0; i < payloadLength; i++)
                frame[3 + i] = fill;
            frame[3] = (byte) (type >> 4);
            frame[4] = (byte) ((type & 0xF) << 4 | fill & 0xF);

            var crc = rtcm3.crc24.crc24q(frame, (uint) (3 + payloadLength), 0);
            frame[3 + payloadLength] = (byte) (crc >> 16);
            frame[3 + payloadLength + 1] = (byte) (crc >> 8);
            frame[3 + payloadLength + 2] = (byte) crc;
            return frame;
        }

        private static byte[] Join(params byte[][] parts)
        {
            return parts.SelectMany(p => p).ToArray();
        }

        private static List<byte[]> Feed(NtripRtcmFramer framer, byte[] data, int step = int.MaxValue)
        {
            var messages = new List<byte[]>();
            for (var offset = 0; offset < data.Length; offset += Math.Min(step, data.Length - offset))
            {
                framer.Feed(data, offset, Math.Min(step, data.Length - offset), (frame, length, type) =>
                {
                    var copy = new byte[length];
                    Buffer.BlockCopy(frame, 0, copy, 0, length);
                    messages.Add(copy);
                });
            }

            return messages;
        }

        private static bool WaitFor(Func<bool> condition, int timeoutMs = 8000)
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                if (condition())
                    return true;
                Thread.Sleep(10);
            }

            return condition();
        }

        /// <summary>One connection a client made to the fake caster.</summary>
        private sealed class Session
        {
            private readonly TcpClient client;
            private readonly StringBuilder received = new StringBuilder();
            private readonly ManualResetEvent clientGone = new ManualResetEvent(false);
            public readonly int Index;
            public string Request = "";

            public Session(TcpClient client, int index)
            {
                this.client = client;
                Index = index;
                client.NoDelay = true;
            }

            /// <summary>What the client sent after its request, such as its position.</summary>
            public string Received
            {
                get
                {
                    lock (received)
                        return received.ToString();
                }
            }

            public void ReadRequest()
            {
                var stream = client.GetStream();
                var text = new StringBuilder();
                var one = new byte[1];
                while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (stream.Read(one, 0, 1) <= 0)
                        break;
                    text.Append((char) one[0]);
                }

                Request = text.ToString();
            }

            public void Send(string text)
            {
                Send(Encoding.ASCII.GetBytes(text));
            }

            public void Send(byte[] data)
            {
                client.GetStream().Write(data, 0, data.Length);
            }

            /// <summary>Sends until the client has gone, with a pause between sends.</summary>
            public void SendRepeatedly(byte[] data, int pauseMs = 30)
            {
                try
                {
                    do
                    {
                        Send(data);
                    } while (!clientGone.WaitOne(pauseMs));
                }
                catch (Exception)
                {
                    // the client closed the connection, which is how these tests end a stream
                }
            }

            /// <summary>Starts gathering what the client sends after its request, until the connection ends.</summary>
            public void Collect()
            {
                new Thread(() =>
                {
                    var buffer = new byte[1024];
                    try
                    {
                        while (true)
                        {
                            var read = client.GetStream().Read(buffer, 0, buffer.Length);
                            if (read <= 0)
                                break;
                            lock (received)
                                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }
                    }
                    catch (Exception)
                    {
                        // closed from this side
                    }
                    finally
                    {
                        clientGone.Set();
                    }
                }) { IsBackground = true }.Start();
            }

            /// <summary>Keeps the connection open until the client closes it.</summary>
            public void ReadUntilClosed()
            {
                clientGone.WaitOne();
            }

            public void Close()
            {
                try
                {
                    client.Close();
                }
                catch (Exception)
                {
                    // already closed
                }
            }
        }

        /// <summary>A caster on this machine. Each connection has its request read and is then handed to the test's code.</summary>
        private sealed class FakeCaster : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly List<Session> sessions = new List<Session>();
            private readonly Action<Session> serve;
            private volatile bool closing;

            public FakeCaster(Action<Session> serve)
            {
                this.serve = serve;
                listener.Start();
                new Thread(Accept) { IsBackground = true }.Start();
            }

            public int Port
            {
                get { return ((IPEndPoint) listener.LocalEndpoint).Port; }
            }

            /// <summary>Connections whose request has been read.</summary>
            public int Connections
            {
                get
                {
                    lock (sessions)
                        return sessions.Count;
                }
            }

            public Session this[int index]
            {
                get
                {
                    lock (sessions)
                        return sessions[index];
                }
            }

            public NtripPreset Preset(bool version1 = true)
            {
                return new NtripPreset
                {
                    Name = "test",
                    Host = "127.0.0.1",
                    Port = Port,
                    MountPoint = "MOUNT",
                    Username = "user",
                    Password = "pass",
                    NtripV1 = version1
                };
            }

            private void Accept()
            {
                while (!closing)
                {
                    TcpClient client;
                    try
                    {
                        client = listener.AcceptTcpClient();
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    new Thread(() => Serve(client)) { IsBackground = true }.Start();
                }
            }

            private void Serve(TcpClient client)
            {
                // a connection is numbered once its request is in, so the numbers follow the order of requests
                var session = new Session(client, -1);
                try
                {
                    session.ReadRequest();
                    lock (sessions)
                    {
                        session = new Session(client, sessions.Count) { Request = session.Request };
                        sessions.Add(session);
                    }

                    session.Collect();
                    serve(session);
                }
                catch (Exception)
                {
                    // the client went away in the middle
                }
                finally
                {
                    session.Close();
                }
            }

            public void Dispose()
            {
                closing = true;
                listener.Stop();
                lock (sessions)
                {
                    foreach (var session in sessions)
                        session.Close();
                }
            }
        }

        /// <summary>A service that hands its messages to a list and reads its position from the test.</summary>
        private static NtripService NewService(List<byte[]> forwarded, Func<NtripPosition> position = null)
        {
            var service = new NtripService
            {
                ConnectTimeoutMs = 3000,
                RetryDelaysMs = new[] { 40 },
                PositionIntervalMs = 200
            };
            service.Forward = (data, length) =>
            {
                var copy = new byte[length];
                Buffer.BlockCopy(data, 0, copy, 0, length);
                lock (forwarded)
                    forwarded.Add(copy);
            };
            service.PositionSource = position ?? (() => null);
            service.VehicleLinked = () => true;
            service.OtherSource = () => null;
            return service;
        }

        private static int Count(List<byte[]> forwarded)
        {
            lock (forwarded)
                return forwarded.Count;
        }

        private static readonly NtripPosition Missoula = new NtripPosition
        {
            Lat = 46.8721,
            Lng = -113.994,
            Alt = 978,
            Quality = 1,
            Sats = 14,
            Hdop = 0.8
        };

        // ---- RTCM framing ----

        [TestMethod]
        public void FramerChecksumMatchesTheExistingDecoder()
        {
            var random = new Random(7);
            for (var n = 0; n < 50; n++)
            {
                var data = new byte[random.Next(1, 600)];
                random.NextBytes(data);
                Assert.AreEqual(rtcm3.crc24.crc24q(data, (uint) data.Length, 0),
                    NtripRtcmFramer.Crc24Q(data, 0, data.Length));
            }
        }

        [TestMethod]
        public void FramerPassesWholeMessagesWithTheirType()
        {
            var a = Frame(1005, 19);
            var b = Frame(1077, 300);
            var types = new List<int>();
            var messages = new List<byte[]>();

            new NtripRtcmFramer().Feed(Join(a, b), 0, a.Length + b.Length, (frame, length, type) =>
            {
                types.Add(type);
                messages.Add(frame.Take(length).ToArray());
            });

            CollectionAssert.AreEqual(new[] { 1005, 1077 }, types);
            CollectionAssert.AreEqual(a, messages[0]);
            CollectionAssert.AreEqual(b, messages[1]);
        }

        [TestMethod]
        public void FramerJoinsMessagesSplitAcrossReads()
        {
            var a = Frame(1074, 140);
            var b = Frame(1084, 90);
            var c = Frame(1230, 12);

            foreach (var step in new[] { 1, 2, 7, 100 })
            {
                var messages = Feed(new NtripRtcmFramer(), Join(a, b, c), step);

                Assert.AreEqual(3, messages.Count, "step " + step);
                CollectionAssert.AreEqual(a, messages[0]);
                CollectionAssert.AreEqual(b, messages[1]);
                CollectionAssert.AreEqual(c, messages[2]);
            }
        }

        [TestMethod]
        public void FramerSkipsJunkAndDamagedMessages()
        {
            var good = Frame(1005, 19);
            var damaged = Frame(1077, 60);
            damaged[10] ^= 0xFF;
            var junk = Encoding.ASCII.GetBytes("Server: caster\r\n\r\n");

            var framer = new NtripRtcmFramer();
            var messages = Feed(framer, Join(junk, damaged, good, junk, good));

            Assert.AreEqual(2, messages.Count);
            CollectionAssert.AreEqual(good, messages[0]);
            CollectionAssert.AreEqual(good, messages[1]);
            Assert.IsTrue(framer.SkippedBytes >= junk.Length * 2);
        }

        [TestMethod]
        public void FramerTakesTheLongestMessageRtcmAllows()
        {
            var longest = Frame(1077, 1023);
            Assert.AreEqual(NtripRtcmFramer.MaxFrame, longest.Length);

            var messages = Feed(new NtripRtcmFramer(), Join(longest, Frame(1005, 19)), 333);

            Assert.AreEqual(2, messages.Count);
            CollectionAssert.AreEqual(longest, messages[0]);
        }

        // ---- the mount point list ----

        private const string Table =
            "SOURCETABLE 200 OK\r\n" +
            "Server: NTRIP Caster 2.0\r\n" +
            "Content-Type: text/plain\r\n" +
            "\r\n" +
            "CAS;rtk2go.com;2101;SNIP;SubCarrier;0;USA;36.11;-115.16;0.0.0.0;0;http://rtk2go.com\r\n" +
            "NET;SNIP;SubCarrier;B;N;http://rtk2go.com;none;support@use-snip.com;\r\n" +
            "STR;MTMissoula;Missoula;RTCM 3.2;1005(10),1074(1),1084(1),1094(1);2;GPS+GLO+GAL;SNIP;USA;46.87;-113.99;0;0;sNTRIP;none;B;N;5200;\r\n" +
            "STR;VRS_RTCM32;Network;RTCM 3.2;;2;GPS+GLO;MTSRN;USA;0.00;0.00;1;1;Trimble;none;B;Y;9600;\r\n" +
            "STR;EastLng;Tokyo;RTCM 3.3;;2;GPS;NONE;JPN;35.68;139.77;0;0;x;none;N;N;0;\r\n" +
            "STR;WrapLng;Lisbon;RTCM 3.3;;2;GPS;NONE;PRT;38.72;350.86;0;0;x;none;N;N;0;\r\n" +
            "STR;;NoName;RTCM 3.3;;2;GPS;NONE;USA;1;1;0;0;x;none;N;N;0;\r\n" +
            "STR;Short\r\n" +
            "ENDSOURCETABLE\r\n";

        [TestMethod]
        public void SourceTableListsTheStreams()
        {
            var list = NtripSourceTable.Parse(Table);

            CollectionAssert.AreEqual(new[] { "MTMissoula", "VRS_RTCM32", "EastLng", "WrapLng", "Short" },
                list.Select(m => m.Name).ToArray());

            var missoula = list[0];
            Assert.AreEqual("Missoula", missoula.Identifier);
            Assert.AreEqual("RTCM 3.2", missoula.Format);
            Assert.AreEqual("GPS+GLO+GAL", missoula.NavSystems);
            Assert.AreEqual("USA", missoula.Country);
            Assert.AreEqual(46.87, missoula.Lat, 1e-9);
            Assert.AreEqual(-113.99, missoula.Lng, 1e-9);
            Assert.IsFalse(missoula.NeedsPosition);
            Assert.IsFalse(missoula.Fee);
            Assert.AreEqual(5200, missoula.Bitrate);

            var vrs = list[1];
            Assert.IsTrue(vrs.NeedsPosition);
            Assert.IsTrue(vrs.NetworkSolution);
            Assert.IsTrue(vrs.Fee);
            Assert.IsFalse(vrs.HasPosition);

            // a longitude given as 0 to 360 is brought into -180 to 180
            Assert.AreEqual(-9.14, list[3].Lng, 1e-9);

            Assert.AreEqual(0, NtripSourceTable.Parse("").Count);
            Assert.AreEqual(0, NtripSourceTable.Parse(null).Count);
            Assert.AreEqual(0, NtripSourceTable.Parse("<html>not a caster</html>").Count);
        }

        [TestMethod]
        public void SourceTableDistancesAreFromTheVehicle()
        {
            var list = NtripSourceTable.Parse(Table);

            NtripSourceTable.SetDistances(list, 46.8721, -113.994);

            Assert.IsTrue(list[0].DistanceKm.Value < 1, "Missoula is where the vehicle is");
            Assert.IsNull(list[1].DistanceKm, "a network stream has no place of its own");
            Assert.AreEqual(8300, list[2].DistanceKm.Value, 300, "Missoula to Tokyo");

            // one degree of latitude is close to 111 km anywhere
            Assert.AreEqual(111.2, NtripSourceTable.DistanceKm(10, 20, 11, 20), 0.2);
        }

        // ---- presets ----

        [TestMethod]
        public void PresetsSurviveSavingAndLoading()
        {
            var store = NtripPresetStore.Parse(null, null, false);
            Assert.AreEqual(1, store.Presets.Count, "there is always one preset to fill in");

            var first = store.Active;
            first.Host = "rtk2go.com";
            first.MountPoint = "MTMissoula";
            first.Username = "me@example.com";
            first.Password = "p@ss:w/rd \"quoted\"";

            var second = store.Add("Work");
            second.Host = "caster.example.com";
            second.Port = 2102;
            second.NtripV1 = true;
            store.ConnectOnStart = true;

            var loaded = NtripPresetStore.Parse(store.PresetsJson(), store.ActiveName, store.ConnectOnStart);

            Assert.AreEqual(2, loaded.Presets.Count);
            Assert.AreEqual("Work", loaded.Active.Name);
            Assert.AreEqual(2102, loaded.Active.Port);
            Assert.IsTrue(loaded.Active.NtripV1);
            Assert.IsTrue(loaded.ConnectOnStart);
            Assert.AreEqual("p@ss:w/rd \"quoted\"", loaded.Presets[0].Password);
            Assert.AreEqual("me@example.com", loaded.Presets[0].Username);
        }

        [TestMethod]
        public void PresetNamesStayUnique()
        {
            var store = NtripPresetStore.Parse(null, null, false);
            var a = store.Active;
            var b = store.Add();
            var c = store.Copy(a);

            Assert.AreEqual("Preset", a.Name);
            Assert.AreEqual("Preset 2", b.Name);
            Assert.AreEqual("Preset copy", c.Name);
            Assert.AreEqual(c.Name, store.Active.Name, "a copy becomes the one in use");

            Assert.IsFalse(store.Rename(c, "preset 2"), "another preset has that name");
            Assert.IsFalse(store.Rename(c, "  "));
            Assert.IsTrue(store.Rename(c, "Field"));
            Assert.AreEqual("Field", store.Active.Name);

            store.Delete(c);
            store.Delete(b);
            store.Delete(a);
            Assert.AreEqual(1, store.Presets.Count, "deleting the last one leaves an empty one");
            Assert.AreEqual("", store.Active.Host);
        }

        [TestMethod]
        public void DamagedSavedPresetsGiveAnEmptyStore()
        {
            foreach (var saved in new[] { "{not json", "[null]", "\"text\"", "[{\"Name\":\"\",\"Port\":99999}]" })
            {
                var store = NtripPresetStore.Parse(saved, "missing", true);

                Assert.AreEqual(1, store.Presets.Count, saved);
                Assert.AreEqual(NtripPreset.DefaultPort, store.Active.Port, saved);
                Assert.AreEqual(store.Presets[0].Name, store.ActiveName, saved);
            }
        }

        [TestMethod]
        public void PresetSaysWhatIsMissing()
        {
            var preset = new NtripPreset();
            Assert.AreEqual("address", preset.MissingField());
            preset.Host = "rtk2go.com";
            Assert.AreEqual("mount point", preset.MissingField());
            preset.MountPoint = "MTMissoula";
            Assert.IsNull(preset.MissingField());
            preset.Port = 0;
            Assert.AreEqual("port", preset.MissingField());

            Assert.AreEqual("rtk2go.com:2101/MTMissoula", new NtripPreset
            {
                Host = " rtk2go.com ",
                MountPoint = "MTMissoula",
                Username = "secret-user",
                Password = "secret"
            }.Target, "the line shown for a connection leaves the login out");
        }

        [TestMethod]
        public void PastedAddressIsReducedToTheHost()
        {
            int? port;

            Assert.AreEqual("rtk2go.com", NtripPreset.CleanHost("rtk2go.com", out port));
            Assert.IsNull(port);

            Assert.AreEqual("rtk2go.com", NtripPreset.CleanHost("  http://rtk2go.com:2101/MTMissoula ", out port));
            Assert.AreEqual(2101, port);

            Assert.AreEqual("caster.example.com", NtripPreset.CleanHost("ntrip://me@example.com:pw@caster.example.com:8080", out port));
            Assert.AreEqual(8080, port);

            Assert.AreEqual("192.168.1.20", NtripPreset.CleanHost("192.168.1.20:2101", out port));
            Assert.AreEqual(2101, port);

            Assert.AreEqual("", NtripPreset.CleanHost(null, out port));
            Assert.IsNull(port);
        }

        // ---- what is sent to the caster ----

        [TestMethod]
        public void VersionOneRequestIsThePlainForm()
        {
            var request = NtripConnection.BuildRequest("caster.example.com", 2101, "MOUNT", "me@example.com",
                "p@ss:word", true, "$GPGGA,ignored");

            StringAssert.StartsWith(request, "GET /MOUNT HTTP/1.0\r\n");
            StringAssert.Contains(request, "\r\nUser-Agent: NTRIP ");
            StringAssert.Contains(request, "\r\nAuthorization: Basic " +
                                           Convert.ToBase64String(Encoding.UTF8.GetBytes("me@example.com:p@ss:word")) + "\r\n");
            StringAssert.EndsWith(request, "\r\n\r\n");
            Assert.IsFalse(request.Contains("Ntrip-Version"));
            Assert.IsFalse(request.Contains("Host:"));
            Assert.IsFalse(request.Contains("GGA"), "a version 1 caster is sent the position after the request");
        }

        [TestMethod]
        public void VersionTwoRequestNamesItsVersionAndPosition()
        {
            var request = NtripConnection.BuildRequest("caster.example.com", 2101, "MOUNT", "", null, false,
                "$GPGGA,1*00");

            StringAssert.StartsWith(request, "GET /MOUNT HTTP/1.1\r\n");
            StringAssert.Contains(request, "\r\nHost: caster.example.com:2101\r\n");
            StringAssert.Contains(request, "\r\nNtrip-Version: Ntrip/2.0\r\n");
            StringAssert.Contains(request, "\r\nNtrip-GGA: $GPGGA,1*00\r\n");
            Assert.IsFalse(request.Contains("Authorization"), "no login was given");
            StringAssert.EndsWith(request, "\r\n\r\n");

            // no mount point asks for the list of them
            StringAssert.StartsWith(NtripConnection.BuildRequest("h", 1, "", null, null, true, null), "GET / HTTP/1.0\r\n");
        }

        [TestMethod]
        public void MountPointIsEscapedOnlyWhereAUrlNeedsIt()
        {
            Assert.AreEqual("RTCM3_MAX", NtripConnection.EscapePath("RTCM3_MAX"));
            Assert.AreEqual("RTCM3", NtripConnection.EscapePath(" /RTCM3 "));
            Assert.AreEqual("Near-RTCM3.1+", NtripConnection.EscapePath("Near-RTCM3.1+"));
            Assert.AreEqual("My%20Base", NtripConnection.EscapePath("My Base"));
            Assert.AreEqual("a%2Fb%3Fc%23d%25", NtripConnection.EscapePath("a/b?c#d%"));
            Assert.AreEqual("Z%C3%BCrich", NtripConnection.EscapePath("Z\u00fcrich"));
            Assert.AreEqual("", NtripConnection.EscapePath(null));
        }

        [TestMethod]
        public void PositionSentenceIsValidNmea()
        {
            var utc = new DateTime(2026, 12, 1, 18, 5, 9, 250, DateTimeKind.Utc);

            var north = NtripGga.Build(new NtripPosition
            {
                Lat = 48.1173,
                Lng = 11.516666666,
                Alt = 545.44,
                Quality = 4,
                Sats = 8,
                Hdop = 0.94
            }, utc);

            StringAssert.StartsWith(north, "$GPGGA,180509.25,4807.0380,N,01131.0000,E,4,08,0.9,545.4,M,0.0,M,,*");

            var south = NtripGga.Build(new NtripPosition { Lat = -33.8568, Lng = -113.994, Alt = -3.2 }, utc);
            StringAssert.Contains(south, ",3351.4080,S,11359.6400,W,1,10,1.0,-3.2,M,");

            foreach (var sentence in new[] { north, south })
            {
                var star = sentence.IndexOf('*');
                var checksum = 0;
                foreach (var c in sentence.Substring(1, star - 1))
                    checksum ^= c;
                Assert.AreEqual(checksum.ToString("X2"), sentence.Substring(star + 1));
            }

            // minutes that round up to 60 carry into the degrees
            Assert.AreEqual("1000.0000", NtripGga.DegreesMinutes(9.9999999999, 2));
            Assert.AreEqual("00000.0000", NtripGga.DegreesMinutes(0, 3));

            // values a GPS with no fix can report must not break the sentence
            var odd = NtripGga.Build(new NtripPosition { Lat = 1, Lng = 1, Alt = double.NaN, Hdop = double.NaN, Sats = 250 }, utc);
            StringAssert.Contains(odd, ",1,99,1.0,0.0,M,");
        }

        // ---- one connection ----

        [TestMethod]
        public void ConnectionReadsAVersionOneStream()
        {
            var data = Join(Frame(1005, 19), Frame(1074, 200));

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.Send(data);
                   }))
            using (var connection = NtripConnection.Open("127.0.0.1", caster.Port, false, 3000))
            {
                connection.Request("MOUNT", "user", "pass", true, null, 3000);

                Assert.AreEqual(200, connection.StatusCode);
                Assert.AreEqual("ICY 200 OK", connection.StatusLine);
                Assert.IsFalse(connection.IsSourceTable);
                CollectionAssert.AreEqual(data, ReadToEnd(connection));
                StringAssert.StartsWith(caster[0].Request, "GET /MOUNT HTTP/1.0\r\n");
            }
        }

        [TestMethod]
        public void ConnectionTakesTheChunkingOutOfAVersionTwoStream()
        {
            var a = Frame(1005, 19);
            var b = Frame(1077, 400);
            var data = Join(a, b, a);

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("HTTP/1.1 200 OK\r\nNtrip-Version: Ntrip/2.0\r\nContent-Type: gnss/data\r\n" +
                                    "Transfer-Encoding: chunked\r\n\r\n");

                       // chunk edges fall inside messages, sizes come in both cases, one has an extension
                       var cuts = new[] { 0, 10, 11, 200, 427, data.Length };
                       for (var i = 0; i + 1 < cuts.Length; i++)
                       {
                           var length = cuts[i + 1] - cuts[i];
                           var size = i % 2 == 0 ? length.ToString("X") : length.ToString("x") + ";note=1";
                           session.Send(size + "\r\n");
                           session.Send(data.Skip(cuts[i]).Take(length).ToArray());
                           session.Send("\r\n");
                           Thread.Sleep(15);
                       }

                       session.Send("0\r\n\r\n");
                       session.ReadUntilClosed();
                   }))
            using (var connection = NtripConnection.Open("127.0.0.1", caster.Port, false, 3000))
            {
                connection.Request("MOUNT", null, null, false, null, 3000);

                Assert.AreEqual(200, connection.StatusCode);
                Assert.IsFalse(connection.IsSourceTable);
                CollectionAssert.AreEqual(data, ReadToEnd(connection));
                Assert.IsTrue(connection.Closed, "the empty chunk ends the stream");
                StringAssert.Contains(caster[0].Request, "Ntrip-Version: Ntrip/2.0");
            }
        }

        [TestMethod]
        public void ConnectionPassesAStreamThatOnlyClaimsToBeChunked()
        {
            var data = Join(Frame(1005, 19), Frame(1084, 150));

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");
                       session.Send(data);
                   }))
            using (var connection = NtripConnection.Open("127.0.0.1", caster.Port, false, 3000))
            {
                connection.Request("MOUNT", null, null, false, null, 3000);

                CollectionAssert.AreEqual(data, ReadToEnd(connection));
            }
        }

        [TestMethod]
        public void ConnectionRecognisesAMountPointListInEitherVersion()
        {
            foreach (var answer in new[]
                     {
                         "SOURCETABLE 200 OK\r\nContent-Type: text/plain\r\n\r\nSTR;A\r\nENDSOURCETABLE\r\n",
                         "HTTP/1.1 200 OK\r\nContent-Type: gnss/sourcetable\r\n\r\nSTR;A\r\nENDSOURCETABLE\r\n"
                     })
            {
                using (var caster = new FakeCaster(session => session.Send(answer)))
                using (var connection = NtripConnection.Open("127.0.0.1", caster.Port, false, 3000))
                {
                    connection.Request("NOPE", null, null, false, null, 3000);

                    Assert.IsTrue(connection.IsSourceTable, answer);
                    Assert.AreEqual(200, connection.StatusCode);
                }
            }
        }

        [TestMethod]
        public void ConnectionReportsACasterThatDoesNotAnswer()
        {
            // closes without a word
            using (var caster = new FakeCaster(session => { }))
            using (var connection = NtripConnection.Open("127.0.0.1", caster.Port, false, 3000))
            {
                var failure = Assert.ThrowsException<NtripException>(() =>
                    connection.Request("MOUNT", null, null, true, null, 3000));
                Assert.AreEqual(NtripFailure.Answer, failure.Failure);
            }

            // accepts and then says nothing
            using (var caster = new FakeCaster(session => session.ReadUntilClosed()))
            using (var connection = NtripConnection.Open("127.0.0.1", caster.Port, false, 3000))
            {
                var clock = Stopwatch.StartNew();
                var failure = Assert.ThrowsException<NtripException>(() =>
                    connection.Request("MOUNT", null, null, true, null, 300));
                Assert.AreEqual(NtripFailure.Network, failure.Failure);
                StringAssert.StartsWith(failure.Message, "No answer from 127.0.0.1:");
                Assert.IsTrue(clock.ElapsedMilliseconds < 2500, "gave up after the time allowed");
            }

            // nothing is listening
            int unused;
            using (var caster = new FakeCaster(session => { }))
                unused = caster.Port;
            var refused = Assert.ThrowsException<NtripException>(() =>
                NtripConnection.Open("127.0.0.1", unused, false, 3000));
            Assert.AreEqual(NtripFailure.Network, refused.Failure);
        }

        private static byte[] ReadToEnd(NtripConnection connection)
        {
            var all = new MemoryStream();
            var buffer = new byte[32768];
            var clock = Stopwatch.StartNew();

            while (!connection.Closed && clock.ElapsedMilliseconds < 5000)
            {
                if (!connection.Poll(100))
                    continue;
                var read = connection.Read(buffer, 0, buffer.Length);
                all.Write(buffer, 0, read);
            }

            return all.ToArray();
        }

        [TestMethod]
        public void MountPointListIsDownloadedFromTheCaster()
        {
            using (var caster = new FakeCaster(session => session.Send(Table)))
            {
                var list = NtripSourceTable.Fetch("127.0.0.1", caster.Port, "user", "pass", 3000);

                Assert.AreEqual(5, list.Count);
                StringAssert.StartsWith(caster[0].Request, "GET / HTTP/1.0\r\n");
            }

            // a caster that keeps the connection open is cut off at the line that closes the table
            using (var caster = new FakeCaster(session =>
                   {
                       session.Send(Table);
                       session.ReadUntilClosed();
                   }))
            {
                var clock = Stopwatch.StartNew();
                Assert.AreEqual(5, NtripSourceTable.Fetch("127.0.0.1", caster.Port, null, null, 3000).Count);
                Assert.IsTrue(clock.ElapsedMilliseconds < 2500);
            }

            using (var caster = new FakeCaster(session => session.Send("HTTP/1.1 401 Unauthorized\r\n\r\n")))
            {
                var failure = Assert.ThrowsException<NtripException>(() =>
                    NtripSourceTable.Fetch("127.0.0.1", caster.Port, "user", "wrong", 3000));
                Assert.AreEqual(NtripFailure.Login, failure.Failure);
            }

            using (var caster = new FakeCaster(session => session.Send("HTTP/1.1 200 OK\r\n\r\n<html>hello</html>")))
            {
                var failure = Assert.ThrowsException<NtripException>(() =>
                    NtripSourceTable.Fetch("127.0.0.1", caster.Port, null, null, 3000));
                StringAssert.Contains(failure.Message, "did not send a list of mount points");
            }
        }

        // ---- the service ----

        [TestMethod]
        public void ServicePassesCorrectionsToTheVehicle()
        {
            var station = Frame(1005, 19);
            var observations = Frame(1074, 180);
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.SendRepeatedly(Join(station, observations));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));
                Assert.IsTrue(service.IsRunning);

                Assert.IsTrue(WaitFor(() => Count(forwarded) >= 6), "messages reached the vehicle");

                // the status is brought up to date a couple of times a second
                Assert.IsTrue(WaitFor(() => service.Status.Receiving && service.Status.Messages >= 6),
                    service.Status.Headline);

                var status = service.Status;
                Assert.AreEqual(NtripState.Connected, status.State);
                Assert.AreEqual("Connected", status.Headline);
                Assert.AreEqual("Connected to 127.0.0.1:" + caster.Port + "/MOUNT", status.Summary);
                Assert.AreEqual("", status.Message);
                Assert.AreEqual("127.0.0.1:" + caster.Port + "/MOUNT", status.Target);
                Assert.AreEqual("1005 1074", status.MessageTypes);
                Assert.IsTrue(status.Bytes >= status.Messages * 25, "bytes " + status.Bytes);
                Assert.IsTrue(status.BytesPerSecond >= 0);
                Assert.AreEqual(0, status.TooLarge);

                lock (forwarded)
                {
                    CollectionAssert.AreEqual(station, forwarded[0]);
                    CollectionAssert.AreEqual(observations, forwarded[1]);
                }

                service.Stop();

                Assert.IsFalse(service.IsRunning);
                Assert.AreEqual(NtripState.Disconnected, service.Status.State);
                Thread.Sleep(150);
                var after = Count(forwarded);
                Thread.Sleep(200);
                Assert.AreEqual(after, Count(forwarded), "nothing is passed on after Stop");
                Assert.AreEqual(1, caster.Connections);
            }
        }

        [TestMethod]
        public void ServiceTellsAVersionOneCasterWhereTheVehicleIs()
        {
            var forwarded = new List<byte[]>();
            NtripPosition position = null;
            var service = NewService(forwarded, () => position);

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.ReadUntilClosed();
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));

                // a network mount point is silent until it knows where the rover is
                Assert.IsTrue(WaitFor(() => service.Status.State == NtripState.Connected));
                Assert.IsTrue(WaitFor(() => service.Status.Message.StartsWith("Waiting for a vehicle position")),
                    service.Status.Message);
                Assert.AreEqual("Connected, waiting for data", service.Status.Headline);
                Assert.AreEqual("Connected to 127.0.0.1:" + caster.Port + "/MOUNT, waiting for data", service.Status.Summary);
                Assert.AreEqual("", caster[0].Received);

                position = Missoula;

                Assert.IsTrue(WaitFor(() => caster[0].Received.Split('\n').Length >= 3), "the position is sent, and sent again");
                var lines = caster[0].Received.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines.Take(2))
                {
                    StringAssert.StartsWith(line, "$GPGGA,");
                    StringAssert.Contains(line, ",4652.3260,N,11359.6400,W,1,14,0.8,978.0,M,");
                }

                Assert.IsTrue(WaitFor(() => service.Status.Message == "Waiting for the caster to send data."),
                    service.Status.Message);

                service.Stop();
            }
        }

        [TestMethod]
        public void ServicePutsThePositionInAVersionTwoRequest()
        {
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded, () => Missoula);
            service.PositionIntervalMs = 60000;

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("HTTP/1.1 200 OK\r\nContent-Type: gnss/data\r\n\r\n");
                       session.SendRepeatedly(Frame(1005, 19));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset(false)));
                Assert.IsTrue(WaitFor(() => Count(forwarded) >= 2));

                StringAssert.Contains(caster[0].Request, "\r\nNtrip-GGA: $GPGGA,");
                StringAssert.Contains(caster[0].Request, ",4652.3260,N,11359.6400,W,");

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceStopsWhenTheLoginIsRefused()
        {
            foreach (var answer in new[]
                     {
                         "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"x\"\r\n\r\n",
                         "HTTP/1.0 403 Forbidden\r\n\r\n",
                         "ERROR - Bad Password\r\n"
                     })
            {
                var service = NewService(new List<byte[]>());

                using (var caster = new FakeCaster(session => session.Send(answer)))
                {
                    Assert.IsNull(service.Start(caster.Preset()));

                    Assert.IsTrue(WaitFor(() => !service.IsRunning), answer);
                    Assert.AreEqual(NtripState.Disconnected, service.Status.State);
                    Assert.AreEqual("The caster refused the user name or password.", service.Status.Message);

                    // asking again and again gets a client blocked, so it must not
                    Thread.Sleep(300);
                    Assert.AreEqual(1, caster.Connections, answer);
                }
            }
        }

        [TestMethod]
        public void ServiceStopsWhenTheMountPointIsUnknown()
        {
            foreach (var answer in new[]
                     {
                         "SOURCETABLE 200 OK\r\nContent-Type: text/plain\r\n\r\nSTR;OTHER;;;;;;;;0;0\r\nENDSOURCETABLE\r\n",
                         "HTTP/1.1 200 OK\r\nContent-Type: gnss/sourcetable\r\n\r\nSTR;OTHER;;;;;;;;0;0\r\nENDSOURCETABLE\r\n",
                         "HTTP/1.1 404 Not Found\r\n\r\n"
                     })
            {
                var service = NewService(new List<byte[]>());

                using (var caster = new FakeCaster(session => session.Send(answer)))
                {
                    Assert.IsNull(service.Start(caster.Preset()));

                    Assert.IsTrue(WaitFor(() => !service.IsRunning), answer);
                    Assert.AreEqual("The caster has no mount point named MOUNT.", service.Status.Message);
                    Thread.Sleep(300);
                    Assert.AreEqual(1, caster.Connections, answer);
                }
            }
        }

        [TestMethod]
        public void ServiceConnectsAgainWhenTheCasterDropsIt()
        {
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);
            var states = new List<NtripState>();

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.Send(Frame(1005 + session.Index, 19));
                       Thread.Sleep(80);

                       // the first two connections are dropped; the third stays
                       if (session.Index >= 2)
                           session.SendRepeatedly(Frame(1230, 12));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));

                Func<List<int>> types = () =>
                {
                    lock (forwarded)
                        return forwarded.Select(f => (f[3] << 4) | (f[4] >> 4)).Distinct().ToList();
                };

                // the third connection's stream is the proof that it came back and stayed
                Assert.IsTrue(WaitFor(() =>
                {
                    states.Add(service.Status.State);
                    return types().Contains(1230);
                }), "connected a third time, saw " + string.Join(" ", types()));

                Assert.AreEqual(3, caster.Connections);
                Assert.IsTrue(states.Contains(NtripState.Reconnecting), "it showed that it was reconnecting");
                Assert.IsTrue(service.IsRunning);
                CollectionAssert.IsSubsetOf(new[] { 1005, 1006, 1007, 1230 }, types(),
                    "messages from every connection got through, saw " + string.Join(" ", types()));

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceKeepsTryingWhenALoginThatWorkedIsRefusedLater()
        {
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);

            using (var caster = new FakeCaster(session =>
                   {
                       // a caster that still holds the dropped session turns the next login down for a while
                       if (session.Index == 1 || session.Index == 2)
                       {
                           session.Send("HTTP/1.1 401 Unauthorized\r\n\r\n");
                           return;
                       }

                       session.Send("ICY 200 OK\r\n");
                       session.Send(Frame(1005, 19));
                       if (session.Index > 0)
                           session.SendRepeatedly(Frame(1005, 19));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));

                Assert.IsTrue(WaitFor(() => caster.Connections >= 4 && service.Status.Receiving), service.Status.Message);
                Assert.IsTrue(service.IsRunning);

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceTriesTheOtherNtripVersionWhenTheCasterMakesNothingOfTheRequest()
        {
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);

            using (var caster = new FakeCaster(session =>
                   {
                       if (session.Request.Contains("Ntrip-Version"))
                       {
                           session.Send("HTTP/1.1 400 Bad Request\r\n\r\n");
                           return;
                       }

                       session.Send("ICY 200 OK\r\n");
                       session.SendRepeatedly(Frame(1005, 19));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset(false)));

                Assert.IsTrue(WaitFor(() => Count(forwarded) >= 2), service.Status.Message);
                Assert.AreEqual(2, caster.Connections);
                StringAssert.StartsWith(caster[0].Request, "GET /MOUNT HTTP/1.1\r\n");
                StringAssert.StartsWith(caster[1].Request, "GET /MOUNT HTTP/1.0\r\n");

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceReplacesAConnectionThatGoesQuiet()
        {
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);
            service.StallTimeoutMs = 250;

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.Send(Frame(1005, 19));

                       // the first connection stays open but says no more, as when a link dies without closing
                       if (session.Index == 0)
                           session.ReadUntilClosed();
                       else
                           session.SendRepeatedly(Frame(1005, 19));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));

                Assert.IsTrue(WaitFor(() => caster.Connections >= 2 && service.Status.Receiving), service.Status.Message);

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceWaitsForASilentCasterWhileThereIsNoPosition()
        {
            var service = NewService(new List<byte[]>());
            service.FirstDataTimeoutMs = 200;
            service.StallTimeoutMs = 200;

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.ReadUntilClosed();
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));
                Assert.IsTrue(WaitFor(() => service.Status.State == NtripState.Connected));

                // with no position to send there is nothing for a network mount point to answer
                Thread.Sleep(700);
                Assert.AreEqual(1, caster.Connections);
                Assert.AreEqual(NtripState.Connected, service.Status.State);

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceWaitsForAPositionBeforeTryingASilentCasterAgain()
        {
            var forwarded = new List<byte[]>();
            NtripPosition position = null;
            var service = NewService(forwarded, () => position);

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");

                       // like a network caster, it hangs up on a client that does not say where it is
                       if (session.Index == 0)
                       {
                           Thread.Sleep(100);
                           return;
                       }

                       session.SendRepeatedly(Frame(1005, 19));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));

                Assert.IsTrue(WaitFor(() => service.Status.State == NtripState.Reconnecting), service.Status.Summary);
                StringAssert.StartsWith(service.Status.Message, "Waiting for a vehicle position");

                // far longer than the wait between attempts, and still it has not logged in again
                Thread.Sleep(500);
                Assert.AreEqual(1, caster.Connections);
                Assert.IsTrue(service.IsRunning);

                position = Missoula;

                Assert.IsTrue(WaitFor(() => Count(forwarded) >= 2), service.Status.Message);
                Assert.AreEqual(2, caster.Connections);
                Assert.IsTrue(WaitFor(() => caster[1].Received.Contains("$GPGGA,")), "the new connection is told the position");

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceLeavesOutMessagesTooLongForMavlink()
        {
            var fits = Frame(1074, NtripService.MaxMavlinkRtcm - 6);
            var tooLong = Frame(1077, NtripService.MaxMavlinkRtcm - 5);
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.Send(Join(tooLong, fits));
                       session.ReadUntilClosed();
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));

                Assert.IsTrue(WaitFor(() => service.Status.TooLarge == 1 && service.Status.Messages == 1), service.Status.Message);
                Assert.AreEqual(1, Count(forwarded));
                Assert.AreEqual(NtripService.MaxMavlinkRtcm, forwarded[0].Length);

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceSaysWhenNoVehicleIsConnected()
        {
            var service = NewService(new List<byte[]>());
            var linked = false;
            service.VehicleLinked = () => linked;

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.SendRepeatedly(Frame(1005, 19));
                   }))
            {
                Assert.IsNull(service.Start(caster.Preset()));

                Assert.IsTrue(WaitFor(() => service.Status.Message.StartsWith("No vehicle is connected")), service.Status.Message);
                Assert.IsTrue(service.Status.Receiving);

                linked = true;
                Assert.IsTrue(WaitFor(() => service.Status.Message == ""), service.Status.Message);

                service.Stop();
            }
        }

        [TestMethod]
        public void ServiceGivesWayToAnotherCorrectionSource()
        {
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);
            string other = "RTK/GPS Inject is already sending corrections.";
            service.OtherSource = () => other;

            using (var caster = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.SendRepeatedly(Frame(1005, 19));
                   }))
            {
                Assert.AreEqual(other, service.Start(caster.Preset()));
                Assert.IsFalse(service.IsRunning);
                Assert.AreEqual(0, caster.Connections);

                other = null;
                Assert.IsNull(service.Start(caster.Preset()));
                Assert.IsTrue(WaitFor(() => Count(forwarded) >= 2));

                // the other source starts while NTRIP is running
                other = "busy";
                Assert.IsTrue(WaitFor(() => !service.IsRunning), "it stopped itself");
                StringAssert.Contains(service.Status.Message, "RTK/GPS Inject");
            }
        }

        [TestMethod]
        public void ServiceNeedsACompletePreset()
        {
            var service = NewService(new List<byte[]>());

            Assert.AreEqual("Enter the address first.", service.Start(new NtripPreset()));
            Assert.AreEqual("Enter the mount point first.", service.Start(new NtripPreset { Host = "rtk2go.com" }));
            Assert.IsFalse(service.IsRunning);
            Assert.AreEqual(NtripState.Disconnected, service.Status.State);
            Assert.AreEqual("Not connected", service.Status.Headline);
            Assert.AreEqual("Not connected", service.Status.Summary);
        }

        [TestMethod]
        public void ServiceKeepsTryingACasterItCannotReach()
        {
            var service = NewService(new List<byte[]>());

            int unused;
            using (var caster = new FakeCaster(session => { }))
                unused = caster.Port;

            Assert.IsNull(service.Start(new NtripPreset { Host = "127.0.0.1", Port = unused, MountPoint = "MOUNT" }));

            Assert.IsTrue(WaitFor(() => service.Status.State == NtripState.Reconnecting && service.Status.Message != ""),
                service.Status.Headline);
            StringAssert.Contains(service.Status.Message, "127.0.0.1:" + unused);
            Assert.AreEqual("Reconnecting to 127.0.0.1:" + unused + "/MOUNT", service.Status.Summary);
            Assert.IsTrue(service.IsRunning, "an unreachable caster may come back, so it keeps trying");

            service.Stop();
            Assert.IsFalse(service.IsRunning);
        }

        [TestMethod]
        public void ServiceSwitchesCastersOnANewStart()
        {
            var forwarded = new List<byte[]>();
            var service = NewService(forwarded);

            using (var first = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.SendRepeatedly(Frame(1005, 19));
                   }))
            using (var second = new FakeCaster(session =>
                   {
                       session.Send("ICY 200 OK\r\n");
                       session.SendRepeatedly(Frame(1006, 21));
                   }))
            {
                Assert.IsNull(service.Start(first.Preset()));
                Assert.IsTrue(WaitFor(() => Count(forwarded) >= 2));

                Assert.IsNull(service.Start(second.Preset()));
                Assert.IsTrue(WaitFor(() => service.Status.Receiving && service.Status.Target.StartsWith("127.0.0.1:" + second.Port)));

                // once the first connection has wound down only the second caster's messages arrive
                Thread.Sleep(200);
                int from;
                lock (forwarded)
                    from = forwarded.Count;
                Assert.IsTrue(WaitFor(() => Count(forwarded) >= from + 3));
                lock (forwarded)
                {
                    foreach (var frame in forwarded.Skip(from))
                        Assert.AreEqual(1006, (frame[3] << 4) | (frame[4] >> 4));
                }

                service.Stop();
            }
        }
    }
}
