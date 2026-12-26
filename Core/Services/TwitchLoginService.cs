using Core.Interfaces;
using Core.Enums;
using Core.Logging;
using Core.Helpers;

namespace Core.Services
{
    /// <summary>
    /// Validates Twitch login state by inspecting the twitch.tv homepage for a logged-in session.
    /// </summary>
    public class TwitchLoginService : LoginServiceBase
    {
        public override async Task ValidateCredentialsAsync(IWebViewHost host)
        {
            AppLogger.Debug("TwitchLogin", "Validating credentials...");
            ConnectionStatus previous = Status == ConnectionStatus.Connected ? ConnectionStatus.Connected : ConnectionStatus.NotConnected;
            UpdateStatus(ConnectionStatus.Connecting);

            if (host == null)
            {
                AppLogger.Warn("TwitchLogin", "Validation aborted: host is null.");
                UpdateStatus(ConnectionStatus.NotConnected);
                return;
            }

            // Without a login cookie there is no login, so twitch.tv is not even opened: its homepage plays live video, which
            // would keep streaming for as long as the account stays signed out.
            bool hasSession = true;

            try
            {
                await host.EnsureInitializedAsync();
                hasSession = !string.IsNullOrEmpty(await host.GetCookieValueAsync("https://twitch.tv", "auth-token"));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TwitchLogin", $"EnsureInitializedAsync failed but continuing: {ex.Message}");
            }

            UpdateStatus(ConnectionStatus.Validating);

            if (!hasSession)
            {
                AppLogger.Info("TwitchLogin", "Twitch not logged in (no login cookie); twitch.tv is not loaded.");
                await StopPageAsync(host, Platform.Twitch);
                UpdateStatus(ConnectionStatus.NotConnected);
                return;
            }

            LoginState state = await NavigateAndGetLoginStateAsync(host, Platform.Twitch, "https://twitch.tv/");

            if (state == LoginState.Unknown)
            {
                AppLogger.Warn("TwitchLogin", $"Could not determine login state; keeping previous status ({previous}).");
                if (previous == ConnectionStatus.NotConnected)
                    await StopPageAsync(host, Platform.Twitch);

                UpdateStatus(previous);
                return;
            }

            bool isLoggedIn = state == LoginState.LoggedIn;
            AppLogger.Info("TwitchLogin", isLoggedIn ? "Twitch connected." : "Twitch not logged in.");

            if (!isLoggedIn)
                await StopPageAsync(host, Platform.Twitch);

            UpdateStatus(isLoggedIn ? ConnectionStatus.Connected : ConnectionStatus.NotConnected);
        }
    }
}