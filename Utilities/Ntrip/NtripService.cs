#if !LIB
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using log4net;

namespace MissionPlanner.Utilities
{
    public enum NtripState
    {
        Disconnected,
        Connecting,
        Connected,
        Reconnecting
    }

    /// <summary>What the NTRIP link is doing. A new one is made for every change, so any thread may read it.</summary>
    public class NtripStatus
    {
        public NtripState State { get; internal set; }

        /// <summary>Connected, and corrections arrived within the last few seconds.</summary>
        public bool Receiving { get; internal set; }

        /// <summary>host:port/mount of the caster in use.</summary>
        public string Target { get; internal set; } = "";

        /// <summary>Why it is not connected, or what a connected link is still waiting for. Empty when all is well.</summary>
        public string Message { get; internal set; } = "";

        public double BytesPerSecond { get; internal set; }
        public long Bytes { get; internal set; }

        /// <summary>RTCM messages passed to the vehicle link.</summary>
        public long Messages { get; internal set; }

        /// <summary>RTCM messages longer than MAVLink can carry, which were dropped.</summary>
        public long TooLarge { get; internal set; }

        /// <summary>The RTCM message numbers seen, in order.</summary>
        public string MessageTypes { get; internal set; } = "";

        /// <summary>One line for the state: "Connected", "Connecting", and so on.</summary>
        public string Headline
        {
            get
            {
                switch (State)
                {
                    case NtripState.Connecting:
                        return "Connecting";
                    case NtripState.Reconnecting:
                        return "Reconnecting";
                    case NtripState.Connected:
                        return Receiving ? "Connected" : "Connected, waiting for data";
                    default:
                        return "Not connected";
                }
            }
        }

        /// <summary>The state with the caster it concerns: "Connected to host:port/mount, waiting for data".</summary>
        public string Summary
        {
            get
            {
                if (State == NtripState.Disconnected || Target == "")
                    return Headline;

                switch (State)
                {
                    case NtripState.Connecting:
                        return "Connecting to " + Target;
                    case NtripState.Reconnecting:
                        return "Reconnecting to " + Target;
                    default:
                        return "Connected to " + Target + (Receiving ? "" : ", waiting for data");
                }
            }
        }
    }

    /// <summary>
    /// The built-in NTRIP client: holds one connection to a caster, sends it the vehicle's position, and
    /// passes the RTCM corrections it returns to every connected vehicle. It reconnects by itself when the
    /// internet drops, and stops only when asked or when the caster turns down the login or the mount point
    /// on the first try.
    /// </summary>
    public class NtripService
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(NtripService));

        /// <summary>The most GPS_RTCM_DATA carries for one RTCM message: four fragments of 180 bytes.</summary>
        public const int MaxMavlinkRtcm = 180 * 4;

        public static NtripService Instance { get; } = new NtripService();

        /// <summary>How long a caster gets to accept the connection, and again to answer the request.</summary>
        public int ConnectTimeoutMs = 20000;

        /// <summary>How long a new connection may stay silent. A network (VRS) mount point can take a minute to start.</summary>
        public int FirstDataTimeoutMs = 90000;

        /// <summary>A connection that was sending and has gone this long without data is dropped and made again.</summary>
        public int StallTimeoutMs = 30000;

        /// <summary>How often the vehicle's position goes to the caster.</summary>
        public int PositionIntervalMs = 10000;

        /// <summary>Waits before each new attempt; the last one repeats.</summary>
        public int[] RetryDelaysMs = { 2000, 5000, 10000, 20000, 30000 };

        /// <summary>A connection that lasted this long starts the waits from the first one again.</summary>
        public int SettledMs = 60000;

        /// <summary>Takes each good RTCM message (buffer, length). Sends it to the connected vehicles unless replaced.</summary>
        public Action<byte[], int> Forward;

        /// <summary>The position reported to the caster, or null when none is known.</summary>
        public Func<NtripPosition> PositionSource;

        /// <summary>Whether a vehicle is connected to receive the corrections.</summary>
        public Func<bool> VehicleLinked;

        /// <summary>Why NTRIP must not run because another correction source is feeding the vehicle, or null.</summary>
        public Func<string> OtherSource;

        private readonly object sync = new object();
        private Run current;
        private volatile NtripStatus status = new NtripStatus();

        public NtripService()
        {
            Forward = SendToVehicles;
            PositionSource = VehiclePosition;
            VehicleLinked = IsVehicleLinked;
            OtherSource = RtkInjectSource;
        }

        public NtripStatus Status
        {
            get { return status; }
        }

        /// <summary>True from Start until Stop, or until the caster turns the login or mount point down.</summary>
        public bool IsRunning
        {
            get
            {
                lock (sync)
                    return current != null;
            }
        }

        /// <summary>The position that would be reported to the caster now, or null when none is known.</summary>
        public NtripPosition CurrentPosition()
        {
            return Ask(PositionSource);
        }

        /// <summary>
        /// Connects with this preset, dropping any connection already running. Returns null when it has
        /// started, otherwise the reason it did not.
        /// </summary>
        public string Start(NtripPreset preset)
        {
            if (preset == null)
                throw new ArgumentNullException(nameof(preset));

            var missing = preset.MissingField();
            if (missing != null)
                return "Enter the " + missing + " first.";

            var other = Ask(OtherSource);
            if (other != null)
                return other;

            Stop();

            var run = new Run(this, preset.Clone());
            lock (sync)
            {
                current = run;
                status = new NtripStatus { State = NtripState.Connecting, Target = run.Preset.Target };
            }

            run.Start();
            return null;
        }

        public void Stop()
        {
            Run run;
            lock (sync)
            {
                run = current;
                current = null;
                if (run != null)
                    status = new NtripStatus { State = NtripState.Disconnected, Target = run.Preset.Target };
            }

            if (run != null)
                run.RequestStop();
        }

        /// <summary>Connects with the saved preset when "Connect on start" is ticked and the preset is complete.</summary>
        public static void ConnectOnStart()
        {
            try
            {
                var store = NtripPresetStore.Load();
                if (store.ConnectOnStart && store.Active.MissingField() == null)
                    Instance.Start(store.Active);
            }
            catch (Exception ex)
            {
                log.Error("NTRIP connect on start failed", ex);
            }
        }

        private void Publish(Run run, NtripStatus update)
        {
            lock (sync)
            {
                if (current == run)
                    status = update;
            }
        }

        /// <summary>The run ended by itself, which only happens when trying again cannot help.</summary>
        private void Finished(Run run, string message)
        {
            lock (sync)
            {
                if (current != run)
                    return;

                current = null;
                status = new NtripStatus
                {
                    State = NtripState.Disconnected,
                    Target = run.Preset.Target,
                    Message = message ?? ""
                };
            }
        }

        private static T Ask<T>(Func<T> source) where T : class
        {
            try
            {
                return source == null ? null : source();
            }
            catch (Exception ex)
            {
                log.Debug(ex);
                return null;
            }
        }

        private static void SendToVehicles(byte[] data, int length)
        {
            MAVLinkInterface[] ports;
            try
            {
                ports = MainV2.Comports.ToArray();
            }
            catch
            {
                // the list changed while it was being copied; the next message goes out as usual
                return;
            }

            foreach (var port in ports)
            {
                try
                {
                    if (port == null || port.BaseStream == null || !port.BaseStream.IsOpen)
                        continue;

                    var mavs = port.MAVlist.ToList();
                    if (mavs.Count == 0)
                        continue;

                    // GPS_RTCM_DATA is not addressed to one vehicle, so a single copy serves the whole link
                    // unless its vehicles speak different MAVLink versions
                    var once = mavs.All(m => m.mavlinkv2 == mavs[0].mavlinkv2);
                    foreach (var mav in mavs)
                    {
                        port.InjectGpsData(mav.sysid, mav.compid, data, (ushort) length, true);
                        if (once)
                            break;
                    }
                }
                catch (Exception ex)
                {
                    log.Debug(ex);
                }
            }
        }

        private static bool IsVehicleLinked()
        {
            try
            {
                foreach (var port in MainV2.Comports.ToArray())
                {
                    if (port != null && port.BaseStream != null && port.BaseStream.IsOpen)
                        return true;
                }
            }
            catch (Exception ex)
            {
                log.Debug(ex);
            }

            return false;
        }

        /// <summary>
        /// The vehicle's GPS position once it has a 3D fix. Nothing stands in for it before then: a network
        /// mount point builds its corrections around the position it is given, so a stale one would do harm.
        /// </summary>
        private static NtripPosition VehiclePosition()
        {
            var port = MainV2.comPort;
            if (port == null || port.BaseStream == null || !port.BaseStream.IsOpen || port.MAV == null)
                return null;

            var cs = port.MAV.cs;
            if (cs == null || cs.gpsstatus < 3 || cs.lat == 0 && cs.lng == 0)
                return null;

            int quality;
            switch ((int) cs.gpsstatus)
            {
                case 4:
                    quality = 2; // DGPS
                    break;
                case 5:
                    quality = 5; // RTK float
                    break;
                case 6:
                    quality = 4; // RTK fixed
                    break;
                default:
                    quality = 1;
                    break;
            }

            // altasl is in the units chosen for display; the caster wants metres
            var toDisplay = CurrentState.multiplieralt;

            return new NtripPosition
            {
                Lat = cs.lat,
                Lng = cs.lng,
                Alt = toDisplay > 0 ? cs.altasl / toDisplay : cs.altasl,
                Quality = quality,
                Sats = (int) cs.satcount,
                Hdop = cs.gpshdop
            };
        }

        /// <summary>The RTK/GPS Inject page feeds the same vehicles, and two sources at once would spoil both.</summary>
        private static string RtkInjectSource()
        {
            var other = GCSViews.ConfigurationView.ConfigSerialInjectGPS.comPort;
            return other != null && other.IsOpen
                ? "RTK/GPS Inject is already sending corrections. Stop it on that page first."
                : null;
        }

        /// <summary>One Start-to-Stop life of the client, with its own thread and its own connections.</summary>
        private sealed class Run
        {
            private readonly NtripService owner;
            private readonly ManualResetEvent stop = new ManualResetEvent(false);
            private readonly Thread thread;
            private readonly object linkLock = new object();
            private NtripConnection link;

            private readonly SortedSet<int> types = new SortedSet<int>();
            private string lastProblem = "";

            // whether the connection in use has delivered anything yet
            private bool gotData;
            private long bytes;
            private long messages;
            private long tooLarge;
            private double rate;

            public NtripPreset Preset { get; }

            public Run(NtripService owner, NtripPreset preset)
            {
                this.owner = owner;
                Preset = preset;
                thread = new Thread(Loop) { IsBackground = true, Name = "ntrip" };
            }

            public void Start()
            {
                thread.Start();
            }

            /// <summary>Closing the connection is what ends a connect or a read that is waiting.</summary>
            public void RequestStop()
            {
                stop.Set();

                NtripConnection open;
                lock (linkLock)
                    open = link;

                if (open != null)
                    open.Dispose();
            }

            private bool Stopping
            {
                get { return stop.WaitOne(0); }
            }

            private string NoMountPoint
            {
                get { return "The caster has no mount point named " + Preset.MountPoint.Trim() + "."; }
            }

            private const string WaitingForPosition =
                "Waiting for a vehicle position. Network (VRS) mount points send nothing until they have one.";

            private void Loop()
            {
                var failures = 0;
                var everConnected = false;
                var otherVersion = false;
                string fatal = null;

                while (!Stopping)
                {
                    var settled = false;
                    var silent = false;
                    NtripConnection open = null;

                    try
                    {
                        Report(everConnected || failures > 0 ? NtripState.Reconnecting : NtripState.Connecting,
                            false, lastProblem);

                        open = new NtripConnection(Preset.Host, Preset.Port);
                        lock (linkLock)
                            link = open;
                        if (Stopping)
                            break;

                        open.Connect(Preset.UseTls, owner.ConnectTimeoutMs, stop);

                        var version1 = Preset.NtripV1 != otherVersion;
                        var position = Ask(owner.PositionSource);
                        var gga = position == null ? null : NtripGga.Build(position, DateTime.UtcNow);
                        open.Request(Preset.MountPoint, Preset.Username, Preset.Password, version1, gga,
                            owner.ConnectTimeoutMs);
                        CheckAnswer(open);

                        everConnected = true;
                        lastProblem = "";
                        log.Info("NTRIP connected to " + Preset.Target + " (" + open.StatusLine + ")");

                        gotData = false;
                        var started = Stopwatch.StartNew();
                        try
                        {
                            Receive(open);
                        }
                        finally
                        {
                            settled = started.ElapsedMilliseconds >= owner.SettledMs;
                            silent = !gotData;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (Stopping || ex is OperationCanceledException)
                            break;

                        var failure = ex as NtripException ??
                                      new NtripException(NtripFailure.Network, "Lost the connection to the caster.", ex);
                        log.Warn("NTRIP " + Preset.Target + ": " + failure.Message, ex);

                        // A wrong login or mount point will not come right by asking again, and casters block
                        // clients that keep asking. Once it has worked, though, the same answers come from a
                        // caster that still holds the old session or a base that has dropped out for a moment.
                        var hopeless = failure is StopException ||
                                       !everConnected && (failure.Failure == NtripFailure.Login ||
                                                          failure.Failure == NtripFailure.MountPoint);
                        if (hopeless)
                        {
                            fatal = failure.Message;
                            break;
                        }

                        // a caster that makes nothing of the request may still take the other NTRIP version
                        if (failure.Failure == NtripFailure.Answer)
                            otherVersion = !otherVersion;

                        lastProblem = failure.Message;
                    }
                    finally
                    {
                        lock (linkLock)
                            link = null;
                        if (open != null)
                            open.Dispose();
                    }

                    if (Stopping)
                        break;

                    // A caster that ended a connection it never sent anything on was most likely waiting to
                    // be told where the rover is. Logging in over and over with nothing to tell it helps
                    // nobody, so hold off until the vehicle has a position.
                    if (silent && Ask(owner.PositionSource) == null)
                    {
                        lastProblem = WaitingForPosition;
                        Report(NtripState.Reconnecting, false, lastProblem);

                        while (Ask(owner.PositionSource) == null)
                        {
                            if (stop.WaitOne(500))
                                return;
                        }

                        lastProblem = "";
                        failures = 0;
                        continue;
                    }

                    Report(NtripState.Reconnecting, false, lastProblem);

                    if (settled)
                        failures = 0;
                    var delays = owner.RetryDelaysMs;
                    var delay = delays == null || delays.Length == 0
                        ? 5000
                        : delays[Math.Min(failures, delays.Length - 1)];
                    failures++;

                    if (stop.WaitOne(delay))
                        break;
                }

                if (!Stopping)
                    owner.Finished(this, fatal);
            }

            /// <summary>Throws unless the caster's answer starts a data stream.</summary>
            private void CheckAnswer(NtripConnection open)
            {
                // a caster that does not know the mount point sends its list of them
                if (open.IsSourceTable)
                    throw new NtripException(NtripFailure.MountPoint, NoMountPoint);

                switch (open.StatusCode)
                {
                    case 200:
                        return;
                    case 401:
                    case 403:
                        throw new NtripException(NtripFailure.Login, "The caster refused the user name or password.");
                    case 404:
                        throw new NtripException(NtripFailure.MountPoint, NoMountPoint);
                }

                var answer = open.StatusLine.Trim();
                if (answer.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    answer.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new NtripException(NtripFailure.Login, "The caster refused the user name or password.");

                throw new NtripException(NtripFailure.Answer, answer.Length > 0 && answer.Length <= 100
                    ? "The caster answered: " + answer
                    : "The caster did not answer with a correction stream.");
            }

            private void Receive(NtripConnection open)
            {
                var framer = new NtripRtcmFramer();
                var buffer = new byte[32768];
                var clock = Stopwatch.StartNew();
                long lastData = 0;
                long waitingSince = 0;
                long nextPosition = 0;
                long nextRate = 1000;
                long nextReport = 0;
                long nextOtherCheck = 1000;
                var havePosition = false;
                long rateBytes = 0;
                long rateSince = 0;
                long bytesHere = 0;
                long messagesHere = 0;

                while (!Stopping)
                {
                    var now = clock.ElapsedMilliseconds;

                    // The position goes out as soon as there is one and then at intervals. A version 2 request
                    // has carried it already, but not every caster reads it from there.
                    if (now >= nextPosition)
                    {
                        var position = Ask(owner.PositionSource);
                        havePosition = position != null;
                        if (havePosition)
                        {
                            open.WriteLine(NtripGga.Build(position, DateTime.UtcNow));
                            nextPosition = now + owner.PositionIntervalMs;
                        }
                        else
                        {
                            // none yet: look again soon, so the caster hears as soon as there is one
                            nextPosition = now + Math.Min(1000, owner.PositionIntervalMs);
                        }
                    }

                    if (open.Poll(50))
                    {
                        var read = open.Read(buffer, 0, buffer.Length);
                        now = clock.ElapsedMilliseconds;

                        if (read > 0)
                        {
                            gotData = true;
                            lastData = waitingSince = now;
                            bytes += read;
                            bytesHere += read;
                            rateBytes += read;

                            framer.Feed(buffer, 0, read, (frame, length, type) =>
                            {
                                messagesHere++;
                                if (types.Count < 64)
                                    types.Add(type);

                                if (length > MaxMavlinkRtcm)
                                {
                                    tooLarge++;
                                    return;
                                }

                                messages++;
                                var forward = owner.Forward;
                                if (forward != null)
                                    forward(frame, length);
                            });
                        }

                        if (open.Closed)
                            throw new NtripException(NtripFailure.Network, "The caster closed the connection.");
                    }
                    else
                    {
                        // a network mount point is silent until it has a position, and that is not a fault
                        if (!gotData && !havePosition)
                            waitingSince = now;

                        if (now - waitingSince > (gotData ? owner.StallTimeoutMs : owner.FirstDataTimeoutMs))
                            throw new NtripException(NtripFailure.Network, gotData
                                ? "The caster stopped sending data."
                                : "The caster connected but sent no data.");
                    }

                    if (now >= nextRate)
                    {
                        rate = rateBytes * 1000.0 / Math.Max(1, now - rateSince);
                        rateBytes = 0;
                        rateSince = now;
                        nextRate = now + 1000;
                    }

                    if (now >= nextOtherCheck)
                    {
                        nextOtherCheck = now + 1000;
                        if (Ask(owner.OtherSource) != null)
                            throw new StopException("Stopped because RTK/GPS Inject started sending corrections.");
                    }

                    if (now >= nextReport)
                    {
                        nextReport = now + 400;
                        var receiving = gotData && now - lastData < 5000;
                        Report(NtripState.Connected, receiving,
                            Waiting(receiving, havePosition, bytesHere, messagesHere, now));
                    }
                }
            }

            /// <summary>What a connected link is still short of, or an empty string when corrections are reaching a vehicle.</summary>
            private string Waiting(bool receiving, bool havePosition, long bytesHere, long messagesHere, long elapsedMs)
            {
                if (!receiving)
                    return havePosition ? "Waiting for the caster to send data." : WaitingForPosition;

                if (messagesHere == 0 && bytesHere > 2000 && elapsedMs > 5000)
                    return "The caster is sending data that is not RTCM 3, so nothing is passed to the vehicle.";

                bool vehicle;
                try
                {
                    var linked = owner.VehicleLinked;
                    vehicle = linked == null || linked();
                }
                catch
                {
                    vehicle = true;
                }

                return vehicle ? "" : "No vehicle is connected, so the corrections are not going anywhere yet.";
            }

            private void Report(NtripState state, bool receiving, string message)
            {
                owner.Publish(this, new NtripStatus
                {
                    State = state,
                    Receiving = receiving,
                    Target = Preset.Target,
                    Message = message ?? "",
                    BytesPerSecond = state == NtripState.Connected ? rate : 0,
                    Bytes = bytes,
                    Messages = messages,
                    TooLarge = tooLarge,
                    MessageTypes = string.Join(" ", types.Take(14)) + (types.Count > 14 ? " ..." : "")
                });
            }
        }

        /// <summary>Ends a run for good, whatever came before.</summary>
        private sealed class StopException : NtripException
        {
            public StopException(string message) : base(NtripFailure.Network, message)
            {
            }
        }
    }
}
#endif
