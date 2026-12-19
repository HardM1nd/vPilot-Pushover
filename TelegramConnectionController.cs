using System;
using System.Threading;

using RossCarlson.Vatsim.Vpilot.Plugins;
using RossCarlson.Vatsim.Vpilot.Plugins.Events;

namespace vPilot_Pushover {
    internal sealed class TelegramConnectionController {

        private readonly IBroker _broker;
        private readonly Drivers.Telegram _telegram;
        private readonly SynchronizationContext _uiContext;
        private bool _connected;
        private bool _observerMode;
        private bool _awaitingDetails;
        private bool _connectionPending;
        private bool _disconnectionPending;
        private Timer _pendingTimeout;

        public TelegramConnectionController(IBroker broker, Drivers.Telegram telegram, SynchronizationContext uiContext) {
            _broker = broker;
            _telegram = telegram;
            _uiContext = uiContext;
        }

        public void Start() {
            _telegram.SendConnectionMenuAsync(
                "vPilot network connection controls.",
                _connected,
                _observerMode,
                _awaitingDetails,
                _connectionPending,
                _disconnectionPending);
        }

        public void HandleMessage(string text, bool isReply) {
            RunOnUiThread(() => ProcessMessage(text, isReply));
        }

        public void OnNetworkConnected(NetworkConnectedEventArgs args) {
            RunOnUiThread(() => {
                _connected = true;
                _observerMode = args.ObserverMode;
                _awaitingDetails = false;
                _connectionPending = false;
                _disconnectionPending = false;
                ClearPendingTimeout();
                SendMenu($"Connected to VATSIM as {args.Callsign}.");
            });
        }

        public void OnNetworkDisconnected() {
            RunOnUiThread(() => {
                _connected = false;
                _awaitingDetails = false;
                _connectionPending = false;
                _disconnectionPending = false;
                ClearPendingTimeout();
                SendMenu("Disconnected from VATSIM.");
            });
        }

        private void ProcessMessage(string text, bool isReply) {
            if (string.Equals(text, Drivers.Telegram.ConnectButtonText, StringComparison.Ordinal)) {
                if (_connected || _connectionPending) {
                    SendMenu("A network connection is already active or pending.");
                    return;
                }

                _awaitingDetails = true;
                SendMenu(
                    "Please send a new message (not a reply) in this format: <callsign> <aircraft type> [SELCAL].\nExample: ABC123 C172\nExample with SELCAL: ABC123 C172 AB-CD");
                return;
            }

            if (string.Equals(text, Drivers.Telegram.DisconnectButtonText, StringComparison.Ordinal)) {
                Disconnect();
                return;
            }

            if (string.Equals(text, Drivers.Telegram.ObserverButtonCheckedText, StringComparison.Ordinal)
                || string.Equals(text, Drivers.Telegram.ObserverButtonUncheckedText, StringComparison.Ordinal)) {
                if (!_awaitingDetails) {
                    SendMenu("Press CONNECT to choose observer mode.");
                    return;
                }

                if (_connected || _connectionPending || _disconnectionPending) {
                    SendMenu("Observer mode can only be changed while disconnected.");
                    return;
                }

                _observerMode = !_observerMode;
                SendMenu($"Observer mode {(_observerMode ? "enabled" : "disabled")}.");
                return;
            }

            if (string.Equals(text, Drivers.Telegram.CancelConnectionButtonText, StringComparison.Ordinal)) {
                if (_awaitingDetails) {
                    _awaitingDetails = false;
                    SendMenu("Connection cancelled.");
                }
                return;
            }

            if (!_awaitingDetails) return;

            string callsign;
            string typeCode;
            string selcalCode;
            if (isReply || !TryParseConnectionDetails(text, out callsign, out typeCode, out selcalCode)) {
                SendMenu(
                    "Please send a new message, not a reply, in this format: <callsign> <aircraft type> [SELCAL].");
                return;
            }

            _awaitingDetails = false;
            _connectionPending = true;
            StartPendingTimeout();
            SendMenu("Connection request sent to vPilot.");

            try {
                if (_observerMode) {
                    _broker.RequestConnectAsObserver(callsign);
                } else {
                    _broker.RequestConnect(callsign, typeCode, selcalCode ?? string.Empty);
                }
            } catch (Exception ex) {
                _connectionPending = false;
                ClearPendingTimeout();
                SendMenu($"vPilot could not start the connection: {ex.GetBaseException().Message}");
            }
        }

        private void Disconnect() {
            if (!_connected || _disconnectionPending) {
                SendMenu("You are not connected to VATSIM.");
                return;
            }

            _disconnectionPending = true;
            StartPendingTimeout();
            SendMenu("Disconnection request sent to vPilot.");

            try {
                _broker.RequestDisconnect();
            } catch (Exception ex) {
                _disconnectionPending = false;
                ClearPendingTimeout();
                SendMenu($"vPilot could not disconnect: {ex.GetBaseException().Message}");
            }
        }

        private void SendMenu(string text) {
            _telegram.SendConnectionMenuAsync(
                text,
                _connected,
                _observerMode,
                _awaitingDetails,
                _connectionPending,
                _disconnectionPending);
        }

        private void StartPendingTimeout() {
            ClearPendingTimeout();
            _pendingTimeout = new Timer(_ => RunOnUiThread(() => {
                if (!_connectionPending && !_disconnectionPending) return;

                _connectionPending = false;
                _disconnectionPending = false;
                _pendingTimeout = null;
                SendMenu("The network request did not complete. You can try again.");
            }), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
        }

        private void ClearPendingTimeout() {
            _pendingTimeout?.Dispose();
            _pendingTimeout = null;
        }

        private void RunOnUiThread(Action action) {
            if (_uiContext != null) {
                _uiContext.Post(_ => action(), null);
            } else {
                action();
            }
        }

        internal static bool TryParseConnectionDetails(string text, out string callsign, out string typeCode, out string selcalCode) {
            callsign = null;
            typeCode = null;
            selcalCode = null;

            if (string.IsNullOrWhiteSpace(text)) return false;

            string[] parts = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts.Length > 3) return false;

            callsign = parts[0];
            typeCode = parts[1];
            if (parts.Length == 3) {
                selcalCode = parts[2];
            } else {
                selcalCode = string.Empty;
            }
            return true;
        }
    }
}
