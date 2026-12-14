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
        /// <summary>SysInternals Handle, used by the Roblox watcher.</summary>
        public static byte[] handle => Read("handle.exe");

        /// <summary>The default logging configuration.</summary>
        public static byte[] log4 => Read("log4.config");

        /// <summary>The Nexus.lua loader script for Account Control.</summary>
        public static string NexusLoader => Encoding.UTF8.GetString(Read("NexusLoader.lua"));

        private static byte[] Read(string Name)
        {
            using Stream Source = Assembly.GetExecutingAssembly().GetManifestResourceStream(Name) ?? throw new FileNotFoundException($"Embedded file {Name} is missing");
            using MemoryStream Buffer = new MemoryStream((int)Source.Length);

            Source.CopyTo(Buffer);

            return Buffer.ToArray();
        }
    }
}
