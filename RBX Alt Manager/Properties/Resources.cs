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
        /// <summary>The default logging configuration.</summary>
        public static byte[] log4 => Read("log4.config");

        /// <summary>Hive.lua, the Account Control client script, as shipped with this version of the app.</summary>
        public static string Hive => Encoding.UTF8.GetString(Read("Hive.lua"));
        public static string HiveLoader => Encoding.UTF8.GetString(Read("HiveLoader.lua"));

        /// <summary>HiveDocs.md, the scripting guide for the Hive.lua shipped with this version of the app.</summary>
        public static string HiveDocs => Encoding.UTF8.GetString(Read("HiveDocs.md"));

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
