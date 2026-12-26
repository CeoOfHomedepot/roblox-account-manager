using RBX_Alt_Manager.UI;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>A saved launch: which accounts go into which game and server, started again with one click.</summary>
    public sealed class LaunchPreset
    {
        public string Name = string.Empty;
        [JsonProperty("PlaceId")] public long Game;

        /// <summary>The game's name when the preset was saved, so the list can show it without asking Roblox.</summary>
        public string PlaceName = string.Empty;

        /// <summary>What the launch panel's Job ID box held: nothing, a job id, "VIP:" plus an access code, or a private server link.</summary>
        public string JobId = string.Empty;

        public List<PresetAccount> Accounts = new List<PresetAccount>();

        /// <summary>When it starts by itself, or null.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public PresetSchedule Schedule;
    }

    /// <summary>An account in a preset. The user id finds it again; the name is only for saying which one is missing.</summary>
    public sealed class PresetAccount
    {
        [JsonProperty("UserId")] public long Id;
        public string Username = string.Empty;
    }

    /// <summary>The launch presets, kept in LaunchPresets.json next to the app.</summary>
    public static class LaunchPresets
    {
        private static readonly string FileName = Path.Combine(Program.DataFolder, "LaunchPresets.json");
        private static readonly object Lock = new object();

        private static List<LaunchPreset> Items;
        private static bool Unreadable; // the file was there but could not be read; it is set aside before anything is written over it

        /// <summary>The list changed. May be raised on any thread.</summary>
        public static event Action Changed;

        // Read the first time the presets are needed; a file that cannot be read is left alone and the list starts empty.
        private static List<LaunchPreset> Loaded()
        {
            if (Items != null) return Items;

            Items = new List<LaunchPreset>();

            try
            {
                if (File.Exists(FileName))
                    Items = (JsonConvert.DeserializeObject<List<LaunchPreset>>(File.ReadAllText(FileName)) ?? new List<LaunchPreset>()).Where(Preset => Preset != null && Preset.Game > 0).ToList();

                foreach (LaunchPreset Preset in Items)
                {
                    Preset.Name ??= string.Empty;
                    Preset.PlaceName ??= string.Empty;
                    Preset.JobId ??= string.Empty;
                    Preset.Schedule = Schedules.Clean(Preset.Schedule);
                    Preset.Accounts = (Preset.Accounts ?? new List<PresetAccount>()).Where(Each => Each != null).ToList();
                }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to load the launch presets: {x.Message}");

                Items = new List<LaunchPreset>();
                Unreadable = true;
            }

            return Items;
        }

        /// <summary>A copy of the list that is safe to read while it changes.</summary>
        public static List<LaunchPreset> Snapshot()
        {
            lock (Lock) return new List<LaunchPreset>(Loaded());
        }

        public static void Add(LaunchPreset Preset)
        {
            lock (Lock) Loaded().Add(Preset);

            Save();
        }

        public static void Remove(LaunchPreset Preset)
        {
            lock (Lock) Loaded().Remove(Preset);

            Save();
        }

        /// <summary>Writes the list and tells the interface. Call after changing a preset in place.</summary>
        public static void Save()
        {
            try
            {
                lock (Lock)
                {
                    List<LaunchPreset> Current = Loaded();

                    if (Unreadable && File.Exists(FileName))
                    {
                        File.Copy(FileName, FileName + ".unreadable", true); // presets that could not be read are kept, not lost

                        Unreadable = false;
                    }

                    if (Current.Count > 0 || File.Exists(FileName))
                    {
                        File.WriteAllText(FileName + ".tmp", JsonConvert.SerializeObject(Current, Formatting.Indented));
                        File.Move(FileName + ".tmp", FileName, true); // never a half-written list
                    }
                }

                SaveProblems.Saved("your presets");
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to save the launch presets: {x.Message}");
                SaveProblems.Failed("your presets", x.Message, () => Ui.Invoke(Save));
            }

            Changed?.Invoke();
        }

        /// <summary>Makes a preset out of accounts and what the launch panel holds.</summary>
        public static LaunchPreset Create(string Name, IEnumerable<Account> Accounts, long PlaceId, string PlaceName, string JobId) => new LaunchPreset
        {
            Name = Name ?? string.Empty,
            Game = PlaceId,
            PlaceName = PlaceName ?? string.Empty,
            JobId = JobId ?? string.Empty,
            Accounts = Accounts.Select(Each => new PresetAccount { Id = Each.RobloxId, Username = Each.Username ?? string.Empty }).ToList()
        };

        /// <summary>
        /// The preset's accounts as they are in the account list now, in the preset's order.
        /// Missing counts the ones that have since been removed from the app.
        /// </summary>
        public static List<Account> AccountsOf(LaunchPreset Preset, out int Missing)
        {
            Account[] All = AccountManager.AccountsSnapshot(); // also asked from the schedules' thread
            List<Account> Found = new List<Account>();

            Missing = 0;

            foreach (PresetAccount Wanted in Preset.Accounts)
            {
                Account Match = (Wanted.Id > 0 ? All.FirstOrDefault(Each => Each != null && Each.RobloxId == Wanted.Id) : null) ??
                    All.FirstOrDefault(Each => Each != null && !string.IsNullOrEmpty(Wanted.Username) && string.Equals(Each.Username, Wanted.Username, StringComparison.OrdinalIgnoreCase));

                if (Match == null) Missing++;
                else if (!Found.Contains(Match)) Found.Add(Match);
            }

            return Found;
        }

        /// <summary>"Private server", "One server" or nothing: where in the game the preset goes.</summary>
        public static string ServerNote(string JobId)
        {
            if (string.IsNullOrWhiteSpace(JobId)) return string.Empty;

            return LaunchLink.IsPrivateServerText(JobId) ? "Private server" : "Chosen server";
        }
    }
}
