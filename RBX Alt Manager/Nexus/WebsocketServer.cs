using System;
using System.Linq;
using System.Threading;
using WebSocketSharp;
using WebSocketSharp.Server;

namespace RBX_Alt_Manager.Nexus
{
    public class WebsocketServer : WebSocketBehavior
    {
        private static int _num = 0;

        private string _name;
        private string _prefix;

        public WebsocketServer() : this("anon#")
        {
        }

        public WebsocketServer(string prefix) => _prefix = prefix;

        private string getName() => Context.QueryString["name"] ?? (_prefix + getNum());
        private int getNum() => Interlocked.Increment(ref _num);

        protected override void OnOpen()
        {
            if (string.IsNullOrEmpty(Context.QueryString["name"]) || string.IsNullOrEmpty(Context.QueryString["id"])) { Context.WebSocket.Close(); return; }

            // A client gets in with this install's key (the Nexus.lua from "Get Nexus.lua" sends it), or without it only from
            // this PC and not from a web page: browsers always send Origin on websockets, executors don't.
            bool KeyValid = NexusServer.IsConnectionKey(Context.QueryString["key"]);

            if (!KeyValid && (!Context.IsLocal || !string.IsNullOrEmpty(Context.Origin)))
            {
                NexusServer.LogRefusal(!string.IsNullOrEmpty(Context.Origin)
                    ? $"Refused a connection from a web page ({Shorten(Context.Origin)})."
                    : $"Refused a connection from {Context.UserEndPoint?.Address} without this PC's key. Click \"Get Nexus.lua\" and put the new file on that PC.");

                Context.WebSocket.Close(CloseStatusCode.PolicyViolation);
                return;
            }

            string jobID = string.IsNullOrEmpty(Context.QueryString["jobId"]) ? "UNKNOWN" : Context.QueryString["jobId"];

            long.TryParse(Context.QueryString["id"], out long UserId);

            _name = getName();

            ControlledAccount Account = NexusServer.Find(Context.QueryString["name"]);

            // The client says which user it is; it must be the account's own user id when that is known
            if (Account != null && Account.LinkedAccount != null && Account.LinkedAccount.UserID > 0 && UserId != Account.LinkedAccount.UserID)
                Account = null;

            if (Account != null)
            {
                Account.Connect(Context);
                Account.InGameJobId = jobID;
            }
            else
                Context.WebSocket.Close();
        }

        private static string Shorten(string Text) => Text.Length > 100 ? Text.Substring(0, 100) + "..." : Text;

        private const int MaxMessageLength = 256 * 1024;

        protected override void OnMessage(MessageEventArgs e)
        {
            if (e.Data == null || e.Data.Length > MaxMessageLength) return;

            if (NexusServer.ContextList.TryGetValue(Context, out ControlledAccount account))
                account.HandleMessage(e.Data);
        }

        protected override void OnClose(CloseEventArgs e)
        {
            if (NexusServer.ContextList.TryGetValue(Context, out ControlledAccount Account))
                Account.Disconnect();
        }

        protected override void OnError(ErrorEventArgs e) => Program.Logger.Error($"WebsocketServer Error {_name}: {e.Message} {e.Exception}");
    }
}