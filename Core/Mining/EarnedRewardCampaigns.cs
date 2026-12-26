using System.Text.Json.Nodes;
using Core.Logging;
using Core.Models;

namespace Core.Mining
{
    /// <summary>
    /// Recognises open reward campaign rewards this account already earned from the inventory's <c>earnedDropRewards</c>.
    /// </summary>
    /// <remarks>
    /// A finished reward leaves <c>viewerRewardDropCampaignsInProgress</c>, and the campaign list carries no viewer state, so
    /// without this it looks like a campaign that was never started. Watching one stream can finish several campaigns at
    /// once, including ones the app was not mining.
    /// </remarks>
    public static class EarnedRewardCampaigns
    {
        /// <summary>
        /// Reads the earned entries out of an <c>Inventory</c> response.
        /// </summary>
        public static IReadOnlyList<JsonObject> ReadEntries(JsonObject? inventoryResponse) =>
            [.. ((((inventoryResponse?["data"] as JsonObject)?["currentUser"] as JsonObject)?["inventory"] as JsonObject)
                ?["earnedDropRewards"]?["edges"] as JsonArray ?? [])
                .Select(edge => edge?["node"]).OfType<JsonObject>()];

        /// <summary>
        /// Marks the rewards of a campaign that Twitch lists as earned as claimed.
        /// </summary>
        /// <param name="campaign">The reward campaign.</param>
        /// <param name="entries">The earned entries, see <see cref="ReadEntries"/>.</param>
        /// <returns>The campaign itself when nothing in it was earned.</returns>
        public static DropsCampaign MarkEarned(DropsCampaign campaign, IReadOnlyList<JsonObject> entries)
        {
            if (!campaign.IsRewardCampaign)
                return campaign;

            List<JsonObject> own = [.. entries.Where(e =>
                Text(e["campaign"], "id") == campaign.Id && Text(e, "status") is ("CLAIMED" or "FULFILLED"))];
            if (own.Count == 0)
                return campaign;

            bool singleGroup = campaign.Rewards.Select(r => r.Id.Split(':')[0]).Distinct().Count() == 1;
            List<DropsReward> rewards = [.. campaign.Rewards.Select(reward => !reward.IsClaimed && own.Any(e => IsEntryFor(e, reward, singleGroup))
                ? reward with { IsClaimed = true, ProgressMinutes = reward.RequiredMinutes, AvailableAt = null }
                : reward)];

            return rewards.SequenceEqual(campaign.Rewards) ? campaign : campaign with { Rewards = rewards.AsReadOnly() };
        }

        /// <summary>
        /// Writes what Twitch lists as earned for these campaigns to the log, and the newest entries to compare with.
        /// </summary>
        public static void Log(IReadOnlyCollection<DropsCampaign> campaigns, IReadOnlyList<JsonObject> entries)
        {
            HashSet<string> ids = [.. campaigns.Select(c => c.Id)];
            List<JsonObject> own = [.. entries.Where(e => Text(e["campaign"], "id") is { } id && ids.Contains(id))];
            AppLogger.Info("RewardGroup", $"Twitch lists {entries.Count} earned reward(s), {own.Count} from open reward campaigns: [{string.Join("; ", own.Select(Describe))}]. " +
                $"Newest: [{string.Join("; ", entries.OrderByDescending(e => Text(e, "earnedAt"), StringComparer.Ordinal).Take(5).Select(Describe))}]");
        }

        private static bool IsEntryFor(JsonObject entry, DropsReward reward, bool singleGroup)
        {
            string[] ids = reward.Id.Split(':');
            string? itemId = Text(entry["item"], "id");

            // A chest hands out its rewards one at a time, so only the reward itself counts.
            if (ids.Length > 1)
                return itemId == ids[1];

            // What can be earned again on another day is only finished when it is a badge, which an account has once.
            if (reward.IsRepeating && Text(entry["item"], "distributionType") != "BADGE")
                return false;

            return Text(entry["group"], "id") is { } groupId ? groupId == ids[0] : singleGroup;
        }

        private static string Describe(JsonObject entry) =>
            $"{Text(entry["item"], "name")} item={Text(entry["item"], "id")} type={Text(entry["item"], "distributionType")} " +
            $"campaign={Text(entry["campaign"], "id")} group={Text(entry["group"], "id") ?? "none"} {Text(entry, "status")} {Text(entry, "earnedAt")}";

        private static string? Text(JsonNode? node, string name) =>
            (node as JsonObject)?[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }
}
