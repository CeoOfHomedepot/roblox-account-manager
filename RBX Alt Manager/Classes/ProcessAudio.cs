using System;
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
        public static bool SetMute(int Pid, bool Mute)
        {
            bool Found = false;
            IMMDeviceEnumerator Enumerator = null;
            IMMDeviceCollection Devices = null;

            try
            {
                // Created by class id rather than through a ComImport class, so the wrapper is never tied to one managed type.
                Enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(MMDeviceEnumeratorId, true));

                if (Enumerator.EnumAudioEndpoints(DATAFLOW_RENDER, DEVICE_STATE_ACTIVE, out Devices) != 0 || Devices == null) return false;
                if (Devices.GetCount(out int DeviceCount) != 0) return false;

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
                                if (Control2.GetProcessId(out uint SessionPid) < 0 || SessionPid != (uint)Pid) continue;
                                if (!(Control is ISimpleAudioVolume Volume)) continue;

                                Guid Context = Guid.Empty;

                                if (Volume.SetMute(Mute, ref Context) == 0) Found = true;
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
            }
            catch (Exception x) when (x is COMException || x is InvalidCastException || x is NotSupportedException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Could not change the mute state of process {Pid}: {x.Message}");
            }
            finally
            {
                Release(Devices);
                Release(Enumerator);
            }

            return Found;
        }

        private static void Release(object ComObject)
        {
            if (ComObject != null && Marshal.IsComObject(ComObject))
                Marshal.ReleaseComObject(ComObject);
        }

        private const int DATAFLOW_RENDER = 0;
        private const int DEVICE_STATE_ACTIVE = 1;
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
