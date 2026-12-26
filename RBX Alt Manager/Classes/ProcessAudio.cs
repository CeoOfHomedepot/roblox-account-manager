using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Mutes or unmutes one process in the Windows volume mixer (the same switch as the per-app mute button).
    /// </summary>
    internal static class ProcessAudio
    {
        /// <summary>
        /// Sets the mute state of every audio session owned by <paramref name="Pid"/>.
        /// Returns false when the process has no audio session yet (it has not played a sound) or audio is unavailable.
        /// </summary>
        public static bool SetMute(int Pid, bool Mute) => Change(Mute, new Dictionary<int, HashSet<string>> { [Pid] = null }, $"process {Pid}") > 0;

        /// <summary>
        /// Unmutes the audio sessions of these processes that are not in their set yet, and adds them to it. So a session that began muted
        /// gets its sound back however late it appears, and one the player mutes in the volume mixer afterwards stays muted.
        /// The sessions are only listed once, however many processes there are.
        /// </summary>
        public static void UnmuteNew(IReadOnlyDictionary<int, HashSet<string>> Known)
        {
            if (Known.Count > 0) Change(false, Known, $"{Known.Count} processes");
        }

        /// <param name="Known">By process id: the sessions to leave alone, and where the changed ones are added. Null changes every one.</param>
        /// <returns>How many sessions were set.</returns>
        private static int Change(bool Mute, IReadOnlyDictionary<int, HashSet<string>> Known, string Whose)
        {
            int Set = 0; // sessions
            HashSet<string> Open = new HashSet<string>(); // their ids have the process id in them, so one set does for every process
            IMMDeviceEnumerator Enumerator = null;
            IMMDeviceCollection Devices = null;

            try
            {
                // Created by class id rather than through a ComImport class, so the wrapper is never tied to one managed type.
                Enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(MMDeviceEnumeratorId, true));

                if (Enumerator.EnumAudioEndpoints(DATAFLOW_RENDER, DEVICE_STATE_ACTIVE, out Devices) != 0 || Devices == null) return 0;
                if (Devices.GetCount(out int DeviceCount) != 0) return 0;

                for (int d = 0; d < DeviceCount; d++)
                {
                    IMMDevice Device = null;
                    object ManagerObject = null;
                    IAudioSessionEnumerator Sessions = null;

                    try
                    {
                        if (Devices.Item(d, out Device) != 0 || Device == null) continue;

                        Guid ManagerId = typeof(IAudioSessionManager2).GUID;

                        if (Device.Activate(ref ManagerId, CLSCTX_ALL, IntPtr.Zero, out ManagerObject) != 0 || ManagerObject == null) continue;
                        if (((IAudioSessionManager2)ManagerObject).GetSessionEnumerator(out Sessions) != 0 || Sessions == null) continue;
                        if (Sessions.GetCount(out int SessionCount) != 0) continue;

                        for (int s = 0; s < SessionCount; s++)
                        {
                            IAudioSessionControl Control = null;

                            try
                            {
                                if (Sessions.GetSession(s, out Control) != 0 || Control == null) continue;
                                if (!(Control is IAudioSessionControl2 Control2)) continue;
                                if (Control2.GetProcessId(out uint SessionPid) < 0 || !Known.TryGetValue((int)SessionPid, out HashSet<string> Done)) continue;

                                string Id = Done == null ? null : InstanceIdOf(Control2);

                                if (Id != null && Control2.GetState(out int State) >= 0 && State == SESSION_EXPIRED) continue; // ended, only still listed
                                if (Id != null) Open.Add(Id);
                                if (Id != null && Done.Contains(Id)) continue;
                                if (!(Control is ISimpleAudioVolume Volume)) continue;

                                Guid Context = Guid.Empty;

                                if (Volume.SetMute(Mute, ref Context) != 0) continue;

                                Set++;

                                if (Id != null) Done.Add(Id);
                            }
                            finally { Release(Control); }
                        }
                    }
                    finally
                    {
                        Release(Sessions);
                        Release(ManagerObject);
                        Release(Device);
                    }
                }

                // Sound that is opened again gets the id of the session before it, so one that has ended is forgotten
                foreach (HashSet<string> Done in Known.Values) Done?.IntersectWith(Open);
            }
            catch (Exception x) when (x is COMException || x is InvalidCastException || x is NotSupportedException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Could not change the mute state of {Whose}: {x.Message}");
            }
            finally
            {
                Release(Devices);
                Release(Enumerator);
            }

            return Set;
        }

        /// <summary>Tells this session apart from every other open one. An earlier one of the same process can have had the same.</summary>
        private static string InstanceIdOf(IAudioSessionControl2 Control)
        {
            if (Control.GetSessionInstanceIdentifier(out IntPtr Text) < 0 || Text == IntPtr.Zero) return null;

            try { return Marshal.PtrToStringUni(Text); }
            finally { Marshal.FreeCoTaskMem(Text); }
        }

        private static void Release(object ComObject)
        {
            if (ComObject != null && Marshal.IsComObject(ComObject))
                Marshal.ReleaseComObject(ComObject);
        }

        private const int DATAFLOW_RENDER = 0;
        private const int DEVICE_STATE_ACTIVE = 1;
        private const int SESSION_EXPIRED = 2;
        private const int CLSCTX_ALL = 23;

        private static readonly Guid MMDeviceEnumeratorId = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int DataFlow, int StateMask, out IMMDeviceCollection Devices);
            // The remaining methods are never called, so they are left off the end of the vtable.
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out int Count);
            [PreserveSig] int Item(int Index, out IMMDevice Device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid InterfaceId, int ClsCtx, IntPtr ActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object Interface);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            // IAudioSessionManager
            [PreserveSig] int GetAudioSessionControl(IntPtr SessionGuid, int StreamFlags, out IntPtr Control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr SessionGuid, int StreamFlags, out IntPtr Volume);
            // IAudioSessionManager2
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator Sessions);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int Count);
            [PreserveSig] int GetSession(int Index, out IAudioSessionControl Session);
        }

        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            [PreserveSig] int GetState(out int State);
            [PreserveSig] int GetDisplayName(out IntPtr Name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Name, ref Guid Context);
            [PreserveSig] int GetIconPath(out IntPtr Path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Path, ref Guid Context);
            [PreserveSig] int GetGroupingParam(out Guid Param);
            [PreserveSig] int SetGroupingParam(ref Guid Param, ref Guid Context);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr Events);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr Events);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            // IAudioSessionControl
            [PreserveSig] int GetState(out int State);
            [PreserveSig] int GetDisplayName(out IntPtr Name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Name, ref Guid Context);
            [PreserveSig] int GetIconPath(out IntPtr Path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Path, ref Guid Context);
            [PreserveSig] int GetGroupingParam(out Guid Param);
            [PreserveSig] int SetGroupingParam(ref Guid Param, ref Guid Context);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr Events);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr Events);
            // IAudioSessionControl2
            [PreserveSig] int GetSessionIdentifier(out IntPtr Id);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr Id);
            [PreserveSig] int GetProcessId(out uint Pid);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference(bool OptOut);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float Level, ref Guid Context);
            [PreserveSig] int GetMasterVolume(out float Level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool Mute, ref Guid Context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool Mute);
        }
    }
}
