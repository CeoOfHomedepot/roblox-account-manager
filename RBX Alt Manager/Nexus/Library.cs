using System;
using System.Collections.Generic;
using System.IO;

namespace RBX_Alt_Manager.Nexus
{
    // The script library: scripts for Roblox that are saved in the app (Account Control, Executor tab) and that any account
    // runs by name with Nexus:Load. A script in Roblox can read them, not change them: it would make other accounts run its code.
    public partial class ControlledAccount
    {
        private bool HandleLibrary(string Command, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Command == "Script.List")
            {
                Reply(true, null, new Dictionary<string, object> { ["Scripts"] = NexusServer.Library.Saved() });
                return true;
            }

            if (Command != "Script.Get") return false;

            string Name = Value("Name");

            // Up to 1 MB each, but never many at once: the connection reads its next request when most of the last answer has left
            if (!NexusServer.Library.Exists(Name)) Reply(false, "There is no saved script with that name under Scripts, Executor.", null);
            else
            {
                string Code;

                try { Code = NexusServer.Library.Read(Name); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Account Control: {Username} could not load {Name}: {x.Message}");
                    Reply(false, x is FileNotFoundException ? "There is no saved script with that name under Scripts, Executor." : "That script could not be read.", null); // the reason can hold a folder of this PC
                    return true;
                }

                Reply(true, null, new Dictionary<string, object> { ["Code"] = Code });
            }

            return true;
        }
    }

    public static partial class NexusServer
    {
        public static readonly ScriptFolder Library = new ScriptFolder("Roblox Scripts");
    }
}
