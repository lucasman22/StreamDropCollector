using System.IO;
using System.Text.Json;
using Core.Logging;

namespace Core.Stores
{
    /// <summary>
    /// Remembers which rewards of Twitch open reward campaigns each account has finished, across restarts.
    /// </summary>
    /// <remarks>
    /// Twitch drops a finished campaign from the viewer's in-progress list while still offering it, so after a restart it
    /// looks like one that was never started.
    /// </remarks>
    public sealed class FinishedRewardsStore
    {
        private static readonly string DefaultFilePath = Path.Combine(
            Environment.ExpandEnvironmentVariables("%APPDATA%"),
            "Stream Drop Collector",
            "FinishedRewards.json");

        /// <summary>
        /// Gets the process-wide store shared by all account miners.
        /// </summary>
        public static FinishedRewardsStore Shared { get; } = new(DefaultFilePath);

        private readonly object _sync = new();
        private readonly string _filePath;

        // "account|campaign|reward" to the campaign's end, after which the entry is useless.
        private Dictionary<string, DateTimeOffset> _finished = new(StringComparer.Ordinal);

        /// <summary>
        /// Creates a store backed by the given JSON file.
        /// </summary>
        public FinishedRewardsStore(string filePath)
        {
            _filePath = filePath;

            try
            {
                if (File.Exists(_filePath))
                    _finished = new(JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(_filePath)) ?? [], StringComparer.Ordinal);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("FinishedRewards", $"Failed loading finished rewards. {ex.Message}");
            }
        }

        /// <summary>Whether the account finished this reward.</summary>
        public bool Contains(string accountId, string campaignId, string rewardId)
        {
            lock (_sync)
                return _finished.ContainsKey(Key(accountId, campaignId, rewardId));
        }

        /// <summary>Remembers that the account finished this reward, until its campaign ends.</summary>
        public void Add(string accountId, string campaignId, string rewardId, DateTimeOffset campaignEndsAt)
        {
            lock (_sync)
            {
                if (_finished.TryAdd(Key(accountId, campaignId, rewardId), campaignEndsAt))
                    Save();
            }
        }

        /// <summary>Forgets a reward Twitch turned out to still be tracking.</summary>
        public void Remove(string accountId, string campaignId, string rewardId)
        {
            lock (_sync)
            {
                if (_finished.Remove(Key(accountId, campaignId, rewardId)))
                    Save();
            }
        }

        private static string Key(string accountId, string campaignId, string rewardId) => $"{accountId}|{campaignId}|{rewardId}";

        private void Save()
        {
            try
            {
                foreach (string ended in _finished.Where(p => p.Value <= DateTimeOffset.Now).Select(p => p.Key).ToList())
                    _finished.Remove(ended);

                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                File.WriteAllText(_filePath, JsonSerializer.Serialize(_finished, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("FinishedRewards", $"Failed saving finished rewards. {ex.Message}");
            }
        }
    }
}
