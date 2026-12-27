using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    // Stands in for early access where its code is missing. That code is not public: it signs members in with Discord and
    // asks the author's server for early versions. GitHub adds it when it builds a release (.github/workflows/release.yml),
    // in the folder "Private", and this file is then left out (see the project file). With this one the feature is simply absent.

    internal enum EarlyOutcome { NotAsked, Build, None, Ended, Unknown }

    internal sealed class EarlyAnswer
    {
        public EarlyOutcome Outcome;
        public ReleaseInfo Build;
    }

    public static class EarlyAccess
    {
        internal const long MaxBytes = 64L * 1024 * 1024;

        public static event Action Changed { add { } remove { } }

        internal static string[] Keys => Array.Empty<string>();

        public static bool Present => false;
        public static bool Wanted => false;
        public static bool SignedIn => false;
        public static bool Following => false;
        public static bool HasAccess => false;
        internal static bool Allowed => false;
        public static bool SigningIn => false;
        public static bool WaitingForBrowser => false;
        public static bool TurnedOffMeanwhile => false;
        public static bool Paused => false;
        public static bool PausedNotice => false;
        internal static bool LeftByUser => true;
        internal static bool JustLeft => false;
        public static string ShownName => null;
        public static string StatusText => string.Empty;

        public static void NoticeSeen() { }
        public static void ForgetProblem() { }
        public static void SetWanted(bool On) { }
        public static void CancelSignIn() { }
        public static void Watch() { }
        public static void Look() { }
        public static void Glance() { }
        internal static void NoteGoingBack(bool Going) { }
        internal static void NoteDownloadFailed() { }

        public static Task<bool> TurnOnAsync() => Task.FromResult(false);
        public static Task<bool> SignInAsync() => Task.FromResult(false);
        public static string TakeLinkedWarning() => null;
        public static Task SignOutAsync() => Task.CompletedTask;

        internal static Task<EarlyAnswer> AskAsync() => Task.FromResult(new EarlyAnswer { Outcome = EarlyOutcome.NotAsked });
        internal static Task<HttpResponseMessage> OpenBuildAsync(Version Wanted, CancellationToken Stop) => throw new UpdateException("Early versions are not part of this build.");
    }
}
