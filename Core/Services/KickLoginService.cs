using Core.Interfaces;
using Core.Logging;
using Core.Enums;
using Core.Helpers;

namespace Core.Services
{
    /// <summary>
    /// Validates Kick login state by inspecting the kick.com homepage for a logged-in session.
    /// </summary>
    public class KickLoginService : LoginServiceBase
    {
        public override async Task ValidateCredentialsAsync(IWebViewHost host)
        {
            AppLogger.Debug("KickLogin", "Validating credentials...");
            ConnectionStatus previous = Status == ConnectionStatus.Connected ? ConnectionStatus.Connected : ConnectionStatus.NotConnected;
            UpdateStatus(ConnectionStatus.Connecting);

            if (host == null)
            {
                AppLogger.Warn("KickLogin", "Validation aborted: host is null.");
                UpdateStatus(ConnectionStatus.NotConnected);
                return;
            }

            // Without a session cookie there is no login, so kick.com is not even opened: its homepage plays live video, which
            // would keep streaming for as long as the account stays signed out.
            bool hasSession = true;

            try
            {
                await host.EnsureInitializedAsync();
                hasSession = !string.IsNullOrEmpty(await host.GetCookieValueAsync("https://kick.com", "session_token"));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("KickLogin", $"EnsureInitializedAsync failed but continuing: {ex.Message}");
            }

            UpdateStatus(ConnectionStatus.Validating);

            if (!hasSession)
            {
                AppLogger.Info("KickLogin", "Kick not logged in (no session cookie); kick.com is not loaded.");
                await StopPageAsync(host);
                UpdateStatus(ConnectionStatus.NotConnected);
                return;
            }

            LoginState state = await NavigateAndGetLoginStateAsync(host, Platform.Kick, "https://kick.com/");

            if (state == LoginState.Unknown)
            {
                AppLogger.Warn("KickLogin", $"Could not determine login state; keeping previous status ({previous}).");
                if (previous == ConnectionStatus.NotConnected)
                    await StopPageAsync(host);

                UpdateStatus(previous);
                return;
            }

            bool isLoggedIn = state == LoginState.LoggedIn;
            AppLogger.Info("KickLogin", isLoggedIn ? "Kick connected." : "Kick not logged in.");

            if (!isLoggedIn)
                await StopPageAsync(host);

            UpdateStatus(isLoggedIn ? ConnectionStatus.Connected : ConnectionStatus.NotConnected);
        }

        /// <summary>
        /// Leaves kick.com so its homepage stops playing video while nobody is signed in.
        /// </summary>
        private static async Task StopPageAsync(IWebViewHost host)
        {
            try
            {
                await host.NavigateToBlankAsync();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("KickLogin", $"Could not leave kick.com while signed out: {ex.Message}");
            }
        }
    }
}