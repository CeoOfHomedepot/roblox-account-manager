using System;

namespace RAM.NetRouting
{
    /// <summary>What went wrong, in a form the caller can branch on (the message says the same thing for a person).</summary>
    public enum RouterError
    {
        Unknown = 0,

        /// <summary>WinDivert needs an elevated process; this one is not.</summary>
        NotElevated,
        /// <summary>WinDivert.dll or WinDivert64.sys could not be written, or what is on disk is not the pinned build.</summary>
        DriverFilesUnavailable,
        /// <summary>Windows refused the driver's signature.</summary>
        DriverSignatureRejected,
        /// <summary>Another program has already loaded a different, incompatible WinDivert driver.</summary>
        DriverVersionConflict,
        /// <summary>Security software or a virtual machine without driver support blocked the driver.</summary>
        DriverBlocked,
        /// <summary>The Base Filtering Engine service is disabled; Windows cannot filter packets without it.</summary>
        FilteringEngineDisabled,
        /// <summary>A WinDivert filter string was rejected. A bug in this library, not a condition of the machine.</summary>
        InvalidFilter,
        /// <summary>WinDivert failed in a way not covered above; <see cref="RouterException.NativeError"/> has the Win32 code.</summary>
        DriverFailure,

        /// <summary>No process has the given ID.</summary>
        ProcessNotFound,
        /// <summary>The router is not running (never started, stopped, or stopped by a fault).</summary>
        NotRunning,

        /// <summary>The relay (proxy or tunnel endpoint) could not be reached.</summary>
        RelayUnreachable,
        /// <summary>The relay answered, but not with the protocol we speak to it.</summary>
        RelayProtocol,
        /// <summary>The SOCKS5 proxy refused our user name and password, or offers no method we support.</summary>
        RelayAuthentication,
        /// <summary>The SOCKS5 proxy does not relay UDP (no UDP ASSOCIATE). Most HTTP-oriented proxies do not.</summary>
        RelayUdpUnsupported,
        /// <summary>The relay was working and then stopped (control connection closed, handshake expired).</summary>
        RelayLost,

        /// <summary>The WireGuard library is not part of this build (it needs the Rust toolchain at build time).</summary>
        WireGuardUnavailable,
        /// <summary>A WireGuard configuration is missing something or has a malformed value.</summary>
        WireGuardConfiguration,
    }

    /// <summary>Every failure this library reports on purpose. Anything else that escapes is a bug.</summary>
    public sealed class RouterException : Exception
    {
        public RouterError Error { get; }

        /// <summary>The Win32 error behind it, or 0.</summary>
        public int NativeError { get; }

        public RouterException(RouterError error, string message, Exception? inner = null, int nativeError = 0)
            : base(message, inner)
        {
            Error = error;
            NativeError = nativeError;
        }
    }
}
