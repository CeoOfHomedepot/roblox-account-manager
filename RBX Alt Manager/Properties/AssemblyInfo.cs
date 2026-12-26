using System.Reflection;
using System.Runtime.InteropServices;

// The version is not here: it is made from the project file for each build.
[assembly: AssemblyTitle("Flam's Account Manager")]
[assembly: AssemblyProduct("Flam's Account Manager")]
[assembly: AssemblyDescription("Based on Roblox Account Manager by ic3w0lf")]
[assembly: AssemblyCopyright("Copyright © ic3w0lf 2020-2024, CeoOfHomedepot 2026")]

// Every Windows function used here is in a DLL in System32. .NET looks next to the exe first otherwise, and that folder is often Downloads,
// where a website can put a rstrtmgr.dll of its own.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
