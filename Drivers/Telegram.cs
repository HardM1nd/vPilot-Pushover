using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace vPilot_Pushover.Drivers
{
    internal class Telegram : HttpNotifierBase
    {

        private const int PollTimeoutSeconds = 30;

        private readonly object _replyableMessagesLock = new object();
        private readonly Dictionary<int, string> _replyableMessages = new Dictionary<int, string>();
        private string _botToken;
        private string _chatId;
        private Action<string, string> _onPrivateMessage;
        private Action<string, bool> _onConnectionMessage;
        private int _receiving;

        internal const string ConnectButtonText = "CONNECT";
        internal const string DisconnectButtonText = "DISCONNECT";
        internal const string ObserverButtonCheckedText = "\u2611 Observer mode";
        internal const string ObserverButtonUncheckedText = "\u2610 Observer mode";
        internal const string CancelConnectionButtonText = "CANCEL";

        protected override void Configure(NotifierConfig config)
        {
            _botToken = config.TelegramBotToken;
            _chatId = config.TelegramChatId;
        }

        public override bool HasValidConfig()
        {
            return !string.IsNullOrWhiteSpace(_botToken) && !string.IsNullOrWhiteSpace(_chatId);
        }

        public override async Task SendMessageAsync(string text, string title = "", int priority = 0, string source = "notification")
        {
            var values = new Dictionary<string, string>
            {
                { "chat_id", _chatId },
                { "text", FormatMessage(text, title) }
            };

            await PostFormAsync($"https://api.telegram.org/bot{_botToken}/sendMessage", values, source);
        }

        public async Task SendPrivateMessageNotificationAsync(string text, string callsign, int priority = 0)
        {
            var values = new Dictionary<string, string>
            {
                { "chat_id", _chatId },
                { "text", FormatMessage(text, callsign) }
            };

            string response = await PostFormAndReadResponseAsync(
                $"https://api.telegram.org/bot{_botToken}/sendMessage",
                values,
                "private message (RelayPrivate)");

            if (response == null) return;

            try
            {
                var result = GetDictionary(new JavaScriptSerializer().DeserializeObject(response));
                if (!GetBoolean(result, "ok"))
                {
                    ReportError($"Telegram rejected the private message: {GetString(result, "description")}");
                    return;
                }

                var sentMessage = GetDictionary(result["result"]);
                var messageId = Convert.ToInt32(sentMessage["message_id"], CultureInfo.InvariantCulture);
                RememberReplyableMessage(messageId, callsign);
            }
            catch (Exception ex)
            {
                ReportError($"Telegram returned an invalid response for a private message: {ex.Message}");
            }
        }

        public void StartReceivingMessages(Action<string, string> onPrivateMessage)
        {
            if (onPrivateMessage == null) throw new ArgumentNullException(nameof(onPrivateMessage));
            _onPrivateMessage = onPrivateMessage;

            if (Interlocked.CompareExchange(ref _receiving, 1, 0) == 0)
            {
                _ = ReceiveUpdatesAsync();
            }
        }

        public void SetConnectionMessageHandler(Action<string, bool> onConnectionMessage)
        {
            _onConnectionMessage = onConnectionMessage;
        }

        public Task SendConnectionMenuAsync(string text, bool connected, bool observer, bool awaitingDetails, bool connectionPending, bool disconnectionPending)
        {
            var keyboard = new List<object[]>();
            if (awaitingDetails)
            {
                keyboard.Add(new object[] { CreateButton(observer ? ObserverButtonCheckedText : ObserverButtonUncheckedText) });
                keyboard.Add(new object[] { CreateButton(CancelConnectionButtonText) });
            }
            else if (connectionPending)
            {
                keyboard.Add(new object[] { CreateButton("CONNECTING...") });
            }
            else if (disconnectionPending)
            {
                keyboard.Add(new object[] { CreateButton("DISCONNECTING...") });
            }
            else if (connected)
            {
                keyboard.Add(new object[] { CreateButton(DisconnectButtonText, "danger") });
            }
            else
            {
                keyboard.Add(new object[] { CreateButton(ConnectButtonText, "success") });
            }

            var replyMarkup = new Dictionary<string, object>
    {
        { "keyboard", keyboard },
        { "resize_keyboard", true },
        { "is_persistent", true }
    };
            var values = new Dictionary<string, string>
    {
        { "chat_id", _chatId },
        { "text", text },
        { "reply_markup", new JavaScriptSerializer().Serialize(replyMarkup) }
    };

            return PostFormAsync($"https://api.telegram.org/bot{_botToken}/sendMessage", values, "connection menu");
        }

        private static Dictionary<string, object> CreateButton(string text, string style = null)
        {
            var button = new Dictionary<string, object>
    {
        { "text", text }
    };
            if (!string.IsNullOrEmpty(style))
            {
                button["style"] = style;
            }
            return button;
        }

        internal bool TryRoutePrivateMessage(string text, int? replyToMessageId, out string callsign, out string message)
        {
            callsign = null;
            message = null;

            if (IsChatCommand(text)) return TryParseChatCommand(text, out callsign, out message);

            if (!replyToMessageId.HasValue) return false;
            lock (_replyableMessagesLock)
            {
                if (!_replyableMessages.TryGetValue(replyToMessageId.Value, out callsign)) return false;
            }

            message = text;
            return !string.IsNullOrWhiteSpace(message);
        }

        internal static bool TryParseChatCommand(string text, out string callsign, out string message)
        {
            callsign = null;
            message = null;

            if (string.IsNullOrWhiteSpace(text)) return false;

            string trimmed = text.Trim();
            if (!trimmed.StartsWith(".chat", StringComparison.OrdinalIgnoreCase)) return false;
            if (trimmed.Length > 5 && !char.IsWhiteSpace(trimmed[5])) return false;

            string arguments = trimmed.Substring(5).Trim();
            if (arguments.Length == 0) return false;

            int separator = arguments.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
            if (separator <= 0) return false;

            callsign = arguments.Substring(0, separator);
            message = arguments.Substring(separator).Trim();
            if (message.Length == 0)
            {
                callsign = null;
                message = null;
                return false;
            }

            return true;
        }

        private async Task ReceiveUpdatesAsync()
        {
            long offset = 0;
            bool discardPendingUpdates = true;

            while (true)
            {
                try
                {
                    string request = discardPendingUpdates
                        ? "getUpdates?offset=-1&timeout=0&allowed_updates=%5B%22message%22%5D"
                        : $"getUpdates?offset={offset}&timeout={PollTimeoutSeconds}&allowed_updates=%5B%22message%22%5D";
                    string response = await Http.Client.GetStringAsync($"https://api.telegram.org/bot{_botToken}/{request}");
                    var root = GetDictionary(new JavaScriptSerializer().DeserializeObject(response));
                    if (!GetBoolean(root, "ok"))
                    {
                        throw new InvalidOperationException($"Telegram getUpdates failed: {GetString(root, "description")}");
                    }

                    var updates = root["result"] as object[];
                    if (updates == null) throw new InvalidOperationException("Telegram returned an invalid getUpdates result.");

                    if (discardPendingUpdates)
                    {
                        foreach (object updateValue in updates)
                        {
                            var update = GetDictionary(updateValue);
                            offset = Math.Max(offset, Convert.ToInt64(update["update_id"], CultureInfo.InvariantCulture) + 1);
                        }
                        discardPendingUpdates = false;
                        continue;
                    }

                    foreach (object updateValue in updates)
                    {
                        var update = GetDictionary(updateValue);
                        offset = Convert.ToInt64(update["update_id"], CultureInfo.InvariantCulture) + 1;
                        ProcessUpdate(update);
                    }
                }
                catch (Exception ex)
                {
                    ReportError($"Telegram message polling failed: {ex.GetBaseException().Message}");
                    await Task.Delay(TimeSpan.FromSeconds(5));
                }
            }
        }

        private void ProcessUpdate(Dictionary<string, object> update)
        {
            object messageValue;
            if (!update.TryGetValue("message", out messageValue)) return;

            try
            {
                var telegramMessage = GetDictionary(messageValue);
                var chat = GetDictionary(telegramMessage["chat"]);
                if (!string.Equals(GetString(chat, "id"), _chatId, StringComparison.Ordinal)) return;

                var sender = GetDictionary(telegramMessage["from"]);
                if (GetBoolean(sender, "is_bot")) return;

                string text = GetString(telegramMessage, "text");
                if (text == null) return;

                int? replyToMessageId = null;
                object replyValue;
                if (telegramMessage.TryGetValue("reply_to_message", out replyValue))
                {
                    var reply = GetDictionary(replyValue);
                    replyToMessageId = Convert.ToInt32(reply["message_id"], CultureInfo.InvariantCulture);
                }

                string callsign;
                string message;
                if (TryRoutePrivateMessage(text, replyToMessageId, out callsign, out message))
                {
                    _onPrivateMessage?.Invoke(callsign, message);
                    return;
                }

                _onConnectionMessage?.Invoke(text, replyToMessageId.HasValue);
            }
            catch (Exception ex)
            {
                ReportError($"Telegram message could not be processed: {ex.GetBaseException().Message}");
            }
        }

        private void RememberReplyableMessage(int messageId, string callsign)
        {
            lock (_replyableMessagesLock)
            {
                _replyableMessages[messageId] = callsign;
            }
        }

        private static string FormatMessage(string text, string title)
        {
            return string.IsNullOrEmpty(title) ? text : $"{title}\n\n{text}";
        }

        private static bool IsChatCommand(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.TrimStart();
            return trimmed.StartsWith(".chat", StringComparison.OrdinalIgnoreCase)
                && (trimmed.Length == 5 || char.IsWhiteSpace(trimmed[5]));
        }

        private static Dictionary<string, object> GetDictionary(object value)
        {
            var dictionary = value as Dictionary<string, object>;
            if (dictionary == null) throw new InvalidOperationException("Telegram returned an invalid message object.");
            return dictionary;
        }

        private static string GetString(Dictionary<string, object> dictionary, string key)
        {
            object value;
            return dictionary.TryGetValue(key, out value) && value != null
                ? Convert.ToString(value, CultureInfo.InvariantCulture)
                : null;
        }

        private static bool GetBoolean(Dictionary<string, object> dictionary, string key)
        {
            object value;
            return dictionary.TryGetValue(key, out value) && value != null && Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }
    }
}