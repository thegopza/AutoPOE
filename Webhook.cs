using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace AutoPOE
{
    internal static class Webhook
    {
        private static readonly HttpClient _http = new HttpClient();

        public static void DiscordNotify(string message)
        {
            try
            {
                if (Core.Settings?.WebhookEnabled?.Value != true)
                    return;

                var url = Core.Settings?.WebhookUrl?.Value;
                if (string.IsNullOrWhiteSpace(url))
                    return;

                _ = SendAsync(url, message);
            }
            catch
            {
                // Never let webhook issues break the plugin
            }
        }

        private static async Task SendAsync(string url, string message)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(message))
                    return;

                // Prefix message with current area name when available
                try
                {
                    if (Core.GameController != null && Core.GameController.InGame)
                    {
                        var areaName = Core.GameController.Area.CurrentArea.Name;
                        if (!string.IsNullOrWhiteSpace(areaName))
                        {
                            message = $"Current Area: {areaName}\n" + message;
                        }
                    }
                }
                catch
                {
                    // Ignore area resolution errors
                }

                // Discord content must be <= 2000 characters
                const int maxLength = 1900;
                if (message.Length > maxLength)
                    message = message.Substring(0, maxLength) + "...";

                var payload = $"{{\"content\":\"{Escape(message)}\"}}";
                using var req = new StringContent(payload, Encoding.UTF8, "application/json");
                await _http.PostAsync(url, req).ConfigureAwait(false);
            }
            catch
            {
                // Ignore HTTP errors
            }
        }

        private static string Escape(string s)
        {
            return (s ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\n")
                .Replace("\n", "\\n");
        }
    }
}
