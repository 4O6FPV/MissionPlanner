#if !LIB
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;

namespace MissionPlanner.Utilities
{
    /// <summary>One saved NTRIP caster login: where to connect and which mount point to use.</summary>
    public class NtripPreset
    {
        public const int DefaultPort = 2101;

        public string Name { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; } = DefaultPort;
        public string MountPoint { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";

        /// <summary>Ask for the stream as NTRIP version 1, which some casters need.</summary>
        public bool NtripV1 { get; set; }

        /// <summary>Casters on the HTTPS port speak TLS.</summary>
        [JsonIgnore]
        public bool UseTls
        {
            get { return Port == 443; }
        }

        /// <summary>host:port/mount, for status lines. Never includes the login.</summary>
        [JsonIgnore]
        public string Target
        {
            get { return (Host ?? "").Trim() + ":" + Port + "/" + (MountPoint ?? "").Trim(); }
        }

        public NtripPreset Clone()
        {
            return (NtripPreset) MemberwiseClone();
        }

        /// <summary>What still has to be filled in before this preset can connect, or null when nothing is.</summary>
        public string MissingField()
        {
            if (string.IsNullOrWhiteSpace(Host))
                return "address";
            if (Port < 1 || Port > 65535)
                return "port";
            if (string.IsNullOrWhiteSpace(MountPoint))
                return "mount point";
            return null;
        }

        /// <summary>
        /// The host name out of whatever was typed or pasted as the address: a scheme, a path and a port are
        /// taken off, and the port is handed back when there was one.
        /// </summary>
        public static string CleanHost(string text, out int? port)
        {
            port = null;
            var host = (text ?? "").Trim();

            var scheme = host.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
                host = host.Substring(scheme + 3);

            // a login pasted with the address belongs in its own fields
            var at = host.LastIndexOf('@');
            if (at >= 0)
                host = host.Substring(at + 1);

            var slash = host.IndexOf('/');
            if (slash >= 0)
                host = host.Substring(0, slash);

            // one colon is host:port; more than one is an IPv6 address, left as typed
            var colon = host.IndexOf(':');
            if (colon >= 0 && colon == host.LastIndexOf(':'))
            {
                int parsed;
                if (int.TryParse(host.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture,
                        out parsed) && parsed >= 1 && parsed <= 65535)
                    port = parsed;
                host = host.Substring(0, colon);
            }

            return host.Trim();
        }

        public override string ToString()
        {
            return Name;
        }
    }

    /// <summary>The saved presets, the one in use, and whether to connect when the program starts.</summary>
    public class NtripPresetStore
    {
        public const string PresetsKey = "ntrip_presets";
        public const string ActiveKey = "ntrip_preset";
        public const string ConnectOnStartKey = "ntrip_connect_on_start";

        public List<NtripPreset> Presets { get; private set; } = new List<NtripPreset>();
        public string ActiveName { get; set; } = "";
        public bool ConnectOnStart { get; set; }

        /// <summary>The preset in use. There is always one.</summary>
        public NtripPreset Active
        {
            get
            {
                EnsureOne();
                return Presets.FirstOrDefault(p => p.Name == ActiveName) ?? Presets[0];
            }
        }

        /// <summary>Builds a store from the saved values. Anything unreadable gives an empty store, not an error.</summary>
        public static NtripPresetStore Parse(string presetsJson, string activeName, bool connectOnStart)
        {
            var store = new NtripPresetStore { ActiveName = activeName ?? "", ConnectOnStart = connectOnStart };

            try
            {
                if (!string.IsNullOrWhiteSpace(presetsJson))
                {
                    var list = JsonConvert.DeserializeObject<List<NtripPreset>>(presetsJson);
                    if (list != null)
                    {
                        foreach (var preset in list)
                        {
                            if (preset == null)
                                continue;
                            preset.Name = store.UniqueName(string.IsNullOrWhiteSpace(preset.Name) ? "Preset" : preset.Name.Trim());
                            preset.Host = preset.Host ?? "";
                            preset.MountPoint = preset.MountPoint ?? "";
                            preset.Username = preset.Username ?? "";
                            preset.Password = preset.Password ?? "";
                            if (preset.Port < 1 || preset.Port > 65535)
                                preset.Port = NtripPreset.DefaultPort;
                            store.Presets.Add(preset);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                store.Presets.Clear();
            }

            store.EnsureOne();
            store.ActiveName = store.Active.Name;
            return store;
        }

        public string PresetsJson()
        {
            return JsonConvert.SerializeObject(Presets, Formatting.None);
        }

        public static NtripPresetStore Load()
        {
            return Parse(Settings.Instance[PresetsKey], Settings.Instance[ActiveKey],
                Settings.Instance.GetBoolean(ConnectOnStartKey, false));
        }

        public void Save()
        {
            Settings.Instance[PresetsKey] = PresetsJson();
            Settings.Instance[ActiveKey] = Active.Name;
            Settings.Instance[ConnectOnStartKey] = ConnectOnStart.ToString();
            try
            {
                Settings.Instance.Save();
            }
            catch
            {
                // the settings are written again when the program closes
            }
        }

        /// <summary>A new blank preset, made the active one.</summary>
        public NtripPreset Add(string name = "Preset")
        {
            var preset = new NtripPreset { Name = UniqueName(name) };
            Presets.Add(preset);
            ActiveName = preset.Name;
            return preset;
        }

        /// <summary>A copy of a preset under a new name, made the active one.</summary>
        public NtripPreset Copy(NtripPreset source)
        {
            var preset = source.Clone();
            preset.Name = UniqueName(source.Name + " copy");
            Presets.Add(preset);
            ActiveName = preset.Name;
            return preset;
        }

        /// <summary>False when the name is empty or another preset already has it.</summary>
        public bool Rename(NtripPreset preset, string name)
        {
            name = (name ?? "").Trim();
            if (name == "" || Presets.Any(p => p != preset && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                return false;

            var wasActive = ActiveName == preset.Name;
            preset.Name = name;
            if (wasActive)
                ActiveName = name;
            return true;
        }

        /// <summary>Removes a preset. The last one is emptied instead, so there is always one to fill in.</summary>
        public void Delete(NtripPreset preset)
        {
            Presets.Remove(preset);
            EnsureOne();
            if (Presets.All(p => p.Name != ActiveName))
                ActiveName = Presets[0].Name;
        }

        /// <summary>The name itself when it is free, otherwise the name with the first free number after it.</summary>
        public string UniqueName(string wanted)
        {
            wanted = string.IsNullOrWhiteSpace(wanted) ? "Preset" : wanted.Trim();
            if (!Presets.Any(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase)))
                return wanted;

            for (var n = 2;; n++)
            {
                var candidate = wanted + " " + n.ToString(CultureInfo.InvariantCulture);
                if (!Presets.Any(p => string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                    return candidate;
            }
        }

        private void EnsureOne()
        {
            if (Presets.Count == 0)
                Presets.Add(new NtripPreset { Name = "Preset" });
        }
    }
}
#endif
