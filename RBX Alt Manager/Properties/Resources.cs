using System.IO;
using System.Reflection;
using System.Text;

namespace RBX_Alt_Manager.Properties
{
    /// <summary>
    /// Files that ship inside the executable and are written to disk when first needed.
    /// Each read goes straight to the assembly, so nothing here stays in memory after use.
    /// </summary>
    internal static class Resources
    {
        /// <summary>SysInternals Handle, used by the Roblox watcher, as a stream to copy or hash without holding it all in memory.</summary>
        public static Stream OpenHandle() => Open("handle.exe");

        /// <summary>The default logging configuration.</summary>
        public static byte[] log4 => Read("log4.config");

        /// <summary>Nexus.lua, the Account Control client script, as shipped with this version of the app.</summary>
        public static string Nexus => Encoding.UTF8.GetString(Read("Nexus.lua"));
        public static string NexusLoader => Encoding.UTF8.GetString(Read("NexusLoader.lua"));

        /// <summary>NexusDocs.md, the scripting guide for the Nexus.lua shipped with this version of the app.</summary>
        public static string NexusDocs => Encoding.UTF8.GetString(Read("NexusDocs.md"));

        private static Stream Open(string Name) => Assembly.GetExecutingAssembly().GetManifestResourceStream(Name) ?? throw new FileNotFoundException($"Embedded file {Name} is missing");

        private static byte[] Read(string Name)
        {
            using Stream Source = Open(Name);
            using MemoryStream Buffer = new MemoryStream((int)Source.Length);

            Source.CopyTo(Buffer);

            return Buffer.ToArray();
        }
    }
}
