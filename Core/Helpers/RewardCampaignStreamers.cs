using System.Text.RegularExpressions;

namespace Core.Helpers
{
    /// <summary>
    /// Reads the streamers an open reward campaign is limited to out of its free-text summary.
    /// </summary>
    /// <remarks>
    /// Twitch gives no channel list for these campaigns; the summary carries a sentence such as "Watch 15 minutes of
    /// /philza streaming Minecraft to earn the Brain Freeze reward!".
    /// </remarks>
    public static partial class RewardCampaignStreamers
    {
        /// <summary>
        /// Extracts the channels named in the sentences about watching.
        /// </summary>
        /// <param name="summary">The campaign summary, or <see langword="null"/>.</param>
        /// <returns>The channel URLs in the order named; empty when any streamer counts.</returns>
        public static IReadOnlyList<string> ParseUrls(string? summary)
        {
            if (string.IsNullOrWhiteSpace(summary))
                return [];

            return [.. SentenceEndRegex().Split(summary)
                .Where(sentence => WatchRegex().IsMatch(sentence))
                .SelectMany(sentence => ChannelRegex().Matches(sentence))
                .Select(match => $"https://www.twitch.tv/{match.Groups["login"].Value.ToLowerInvariant()}")
                .Distinct()];
        }

        [GeneratedRegex(@"[.!?](?=\s|$)|[\r\n]+")]
        private static partial Regex SentenceEndRegex();

        [GeneratedRegex(@"\bwatch(?:ing)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex WatchRegex();

        // Only a slash that starts a word names a channel; "FireRed/LeafGreen" and links to other pages do not.
        [GeneratedRegex(@"(?<![^\s(,])(?:(?:https?://)?(?:www\.)?twitch\.tv)?/(?!(?:directory|drops|videos|search|settings|category|browse)\b)(?<login>[a-z0-9]\w{2,24})(?![\w/])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex ChannelRegex();
    }
}
