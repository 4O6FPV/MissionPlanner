#if !LIB
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace MissionPlanner.Utilities
{
    /// <summary>One stream a caster offers, from an STR line of its source table.</summary>
    public class NtripMountPoint
    {
        public string Name = "";
        /// <summary>Usually the nearest town.</summary>
        public string Identifier = "";
        public string Format = "";
        public string FormatDetails = "";
        public string NavSystems = "";
        public string Network = "";
        public string Country = "";
        public double Lat;
        public double Lng;
        /// <summary>The caster wants the rover's position (a GGA sentence) before it sends data.</summary>
        public bool NeedsPosition;
        /// <summary>Corrections worked out from a network of stations (VRS and the like), not one base.</summary>
        public bool NetworkSolution;
        public string Generator = "";
        public bool Fee;
        public int Bitrate;

        /// <summary>From the vehicle, when its position is known.</summary>
        public double? DistanceKm;

        public bool HasPosition
        {
            get { return !(Lat == 0 && Lng == 0) && Math.Abs(Lat) <= 90 && Math.Abs(Lng) <= 180; }
        }
    }

    /// <summary>Asks a caster for its list of mount points.</summary>
    public static class NtripSourceTable
    {
        // rtk2go lists well over a thousand streams in about 200 kB; this is far above any real table
        private const int MaxBytes = 4 * 1024 * 1024;

        /// <summary>The STR lines of a source table. Everything else in the text is skipped.</summary>
        public static List<NtripMountPoint> Parse(string text)
        {
            var list = new List<NtripMountPoint>();
            if (string.IsNullOrEmpty(text))
                return list;

            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (!line.StartsWith("STR;", StringComparison.OrdinalIgnoreCase))
                    continue;

                // STR;mountpoint;identifier;format;format-details;carrier;nav-system;network;country;
                //     latitude;longitude;nmea;solution;generator;compr-encryp;authentication;fee;bitrate;misc
                var f = line.Split(';');
                if (f.Length < 2 || f[1].Trim() == "")
                    continue;

                var mp = new NtripMountPoint
                {
                    Name = f[1].Trim(),
                    Identifier = Field(f, 2),
                    Format = Field(f, 3),
                    FormatDetails = Field(f, 4),
                    NavSystems = Field(f, 6),
                    Network = Field(f, 7),
                    Country = Field(f, 8),
                    Lat = Number(Field(f, 9)),
                    Lng = Number(Field(f, 10)),
                    NeedsPosition = Field(f, 11) == "1",
                    NetworkSolution = Field(f, 12) == "1",
                    Generator = Field(f, 13),
                    Fee = Field(f, 16).Equals("Y", StringComparison.OrdinalIgnoreCase),
                    Bitrate = (int) Number(Field(f, 17))
                };

                // some casters give longitude as 0..360
                if (mp.Lng > 180 && mp.Lng <= 360)
                    mp.Lng -= 360;

                list.Add(mp);
            }

            return list;
        }

        private static string Field(string[] fields, int index)
        {
            return index < fields.Length ? fields[index].Trim() : "";
        }

        private static double Number(string text)
        {
            double value;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                   !double.IsNaN(value) && !double.IsInfinity(value)
                ? value
                : 0;
        }

        /// <summary>Sets each mount point's distance from a position. Those without a position of their own get none.</summary>
        public static void SetDistances(IEnumerable<NtripMountPoint> list, double lat, double lng)
        {
            foreach (var mp in list)
                mp.DistanceKm = mp.HasPosition ? DistanceKm(lat, lng, mp.Lat, mp.Lng) : (double?) null;
        }

        /// <summary>Great-circle distance in kilometres.</summary>
        public static double DistanceKm(double lat1, double lng1, double lat2, double lng2)
        {
            const double deg2rad = Math.PI / 180.0;
            var dLat = (lat2 - lat1) * deg2rad;
            var dLng = (lng2 - lng1) * deg2rad;
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                    Math.Cos(lat1 * deg2rad) * Math.Cos(lat2 * deg2rad) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
            return 6371.0088 * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        }

        /// <summary>
        /// Downloads and parses the caster's source table. Throws NtripException, with a message fit to show,
        /// when the caster cannot be reached, refuses the login, or answers with something that is not a
        /// source table.
        /// </summary>
        public static List<NtripMountPoint> Fetch(string host, int port, string username, string password,
            int timeoutMs = 15000)
        {
            host = (host ?? "").Trim();
            if (host == "")
                throw new NtripException(NtripFailure.Answer, "Enter the caster's address first.");

            string status;
            int code;
            var text = Download(host, port, username, password, timeoutMs, out status, out code);

            if (code == 401 || code == 403)
            {
                throw new NtripException(NtripFailure.Login, string.IsNullOrEmpty(username)
                    ? "The caster wants a user name and password before it will list its mount points."
                    : "The caster refused the user name or password.");
            }

            var list = Parse(text);
            if (list.Count == 0)
            {
                throw new NtripException(NtripFailure.Answer, status.Length > 0 && status.Length <= 100
                    ? "The caster did not send a list of mount points. It answered: " + status
                    : "The caster did not send a list of mount points.");
            }

            return list;
        }

        private static string Download(string host, int port, string username, string password, int timeoutMs,
            out string status, out int code)
        {
            using (var connection = NtripConnection.Open(host, port, port == 443, timeoutMs))
            {
                // asking for no mount point gets the table; a version 1 request is one every caster answers
                connection.Request("", username, password, true, null, timeoutMs);
                status = connection.StatusLine.Trim();
                code = connection.StatusCode;
                if (code == 401 || code == 403)
                    return "";

                using (var received = new MemoryStream())
                {
                    var buffer = new byte[32768];
                    var idle = Stopwatch.StartNew();

                    // most casters close after the table; one that stays open is cut off at the closing line
                    while (received.Length < MaxBytes && !connection.Closed && idle.ElapsedMilliseconds < timeoutMs)
                    {
                        if (!connection.Poll(250))
                            continue;

                        var read = connection.Read(buffer, 0, buffer.Length);
                        if (read <= 0)
                            continue;

                        received.Write(buffer, 0, read);
                        idle.Restart();

                        if (EndsTable(received))
                            break;
                    }

                    return Encoding.UTF8.GetString(received.ToArray());
                }
            }
        }

        private static readonly byte[] EndMarker = Encoding.ASCII.GetBytes("ENDSOURCETABLE");

        /// <summary>True when the last bytes received hold the line that closes a source table.</summary>
        private static bool EndsTable(MemoryStream received)
        {
            var length = (int) received.Length;
            var window = Math.Min(length, EndMarker.Length + 8);
            var data = received.GetBuffer();

            for (var start = length - window; start <= length - EndMarker.Length; start++)
            {
                var match = true;
                for (var i = 0; i < EndMarker.Length; i++)
                {
                    if (data[start + i] != EndMarker[i])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                    return true;
            }

            return false;
        }
    }
}
#endif
