using System.Text.Json.Nodes;
using Core.Helpers;
using Core.Interfaces;
using Core.Logging;
using Core.Mining;
using Core.Models;
using Core.Enums;

namespace Core.Services
{
    /// <summary>
    /// Provides access to Twitch drops campaigns and related functionality.
    /// </summary>
    /// <remarks>Use this provider to retrieve active Twitch drops campaigns for integration with
    /// drops-enabled applications or services. This class is intended to be used in conjunction with a compatible web
    /// view host to access Twitch campaign data.</remarks>
    public class TwitchDropsProvider(IGqlService gql) : DropsCampaignProviderBase
    {
        /// <summary>
        /// Gets the platform associated with this instance.
        /// </summary>
        public override Platform Platform => Platform.Twitch;

        /// <summary>
        /// Gets the ids of every campaign Twitch offered this account during the last load, including ones left out of the
        /// result, or <see langword="null"/> before the first load.
        /// </summary>
        public IReadOnlySet<string>? ListedCampaignIds { get; private set; }

        public override async Task<IReadOnlyList<DropsCampaign>> GetActiveCampaignsAsync(IWebViewHost host, CancellationToken ct = default)
        {
            try
            {
                AppLogger.Debug("TwitchDrops", "Fetching active campaigns started.");
                await host.EnsureInitializedAsync();

                JsonArray dashboard = await gql.QueryFullDropsDashboardAsync(ct);

                JsonObject ongoingCampaigns = dashboard[0]!.AsObject();
                JsonObject activeCampaigns = dashboard[1]!.AsObject();

                JsonArray? campaigns = activeCampaigns["data"]?["currentUser"]?["dropCampaigns"]?.AsArray();

                string userId = activeCampaigns["data"]?["currentUser"]?["id"]?.GetValue<string>() ?? "";
                gql.UserId = userId;

                KnownGames = CollectKnownGames(activeCampaigns["data"]);

                (IReadOnlySet<string>? listedDrops, IReadOnlySet<string>? listedRewards) = ReadListedCampaignIds(activeCampaigns);
                ListedCampaignIds = new HashSet<string>([.. listedDrops ?? new HashSet<string>(), .. listedRewards ?? new HashSet<string>()], StringComparer.Ordinal);

                // "Open reward campaigns" are a separate Twitch system with their own progress inventory; they are mined by
                // watching a channel in a participating category, and claimed manually on Twitch.
                List<DropsCampaign> rewardCampaigns = await GetRewardCampaignsAsync(activeCampaigns, ct);

                IReadOnlyList<JsonObject> earnedRewards = EarnedRewardCampaigns.ReadEntries(ongoingCampaigns);
                EarnedRewardCampaigns.Log(rewardCampaigns, earnedRewards);
                rewardCampaigns = [.. rewardCampaigns.Select(c => EarnedRewardCampaigns.MarkEarned(c, earnedRewards))];

                campaigns?.RemoveAll(campaign =>
                {
                    if (campaign is not JsonObject campaignObj)
                        return true; // Remove

                    string campaignLabel = $"{campaignObj["name"]} ({campaignObj["id"]})";

                    if (GetUnavailableReason(campaignObj) is { } reason)
                    {
                        AppLogger.Debug("TwitchDrops", $"Filtered out '{campaignLabel}': {reason}");
                        return true; // Remove
                    }

                    return false; // Keep
                });

                AppLogger.Debug("TwitchDrops", $"Campaigns after status/account filter: count={campaigns?.Count ?? 0}");

                if (campaigns == null || campaigns.Count == 0)
                {
                    AppLogger.Warn("TwitchDrops", "No Twitch campaigns remained after filtering.");
                    return rewardCampaigns.AsReadOnly();
                }

                List<(string dropID, string channelLogin)> requests = new List<(string dropID, string channelLogin)>();

                foreach (JsonNode? campaign in campaigns)
                {
                    if (campaign is not JsonObject campObj)
                        continue;

                    string? dropId = campObj.TryGetPropertyValue("id", out JsonNode? idNode) ? idNode?.GetValue<string>() : null;
                    if (string.IsNullOrEmpty(dropId))
                        continue;

                    requests.Add((dropId, userId));
                }

                if (requests.Count == 0)
                {
                    AppLogger.Debug("TwitchDrops", "No valid dropIDs to query.");
                    AppLogger.Warn("TwitchDrops", "No valid drop IDs available for details query.");
                    return rewardCampaigns.AsReadOnly();
                }

                // Fetch the full details in batches
                Dictionary<string, JsonObject> campaignDetails = await gql.QueryDropCampaignDetailsBatchAsync(requests, ct);

                AppLogger.Debug("TwitchDrops", $"Successfully fetched detailed data for {campaignDetails.Count} campaigns.");
                AppLogger.Debug("TwitchDrops", $"Campaign details fetched. requested={requests.Count}, received={campaignDetails.Count}");

                List<DropsCampaign> result = new List<DropsCampaign>();
                foreach (JsonObject camp in campaignDetails.Values)
                {
                    DropsCampaign? dropCampaign = ParseCampaignFromDetails(camp);

                    if (dropCampaign != null)
                        result.Add(dropCampaign);
                }

                JsonArray dropCampaignsInProgress = ongoingCampaigns["data"]?["currentUser"]?["inventory"]?["dropCampaignsInProgress"]?.AsArray() ?? new JsonArray();

                // Already finished/claimed drops. "gameEventDropsConnection" often returns a GQL
                // "service error" (null) on Twitch's backend, so already-claimed rewards with no in-progress
                // record (e.g. lower tiers auto-claimed alongside a higher one) must come from
                // "earnedDropRewards" instead - its edge nodes carry item.id (== the reward's benefit id,
                // i.e. DropInstanceId) and a "CLAIMED" status.
                JsonArray earnedDropRewardEdges = ongoingCampaigns["data"]?["currentUser"]?["inventory"]?["earnedDropRewards"]?["edges"]?.AsArray() ?? new JsonArray();

                // Everything ever claimed, by benefit id, with when it was last awarded ("gameEventDropsConnection",
                // paged by the GQL service). Badges are one-per-account, so any past claim counts for them. Other
                // benefits only count when awarded during the campaign itself (see EarnedRewardMatcher.IsClaimedByAwardHistory).
                Dictionary<string, DateTimeOffset> lastAwardedByBenefitId = [];
                foreach (JsonNode? edge in ongoingCampaigns["data"]?["currentUser"]?["inventory"]?["gameEventDropsConnection"]?["edges"]?.AsArray() ?? [])
                {
                    string? benefitId = edge?["node"]?["benefit"]?["id"]?.GetValue<string>();
                    if (benefitId == null)
                        continue;

                    DateTimeOffset.TryParse(edge?["node"]?["lastAwardedAt"]?.GetValue<string>(), out DateTimeOffset awardedAt);
                    if (!lastAwardedByBenefitId.TryGetValue(benefitId, out DateTimeOffset known) || awardedAt > known)
                        lastAwardedByBenefitId[benefitId] = awardedAt;
                }

                HashSet<string> claimedBenefitIds = [.. lastAwardedByBenefitId.Keys];

                // How far back "earnedDropRewards" reaches; older awards are only known from the history above.
                DateTimeOffset? oldestEarnedAt = null;
                foreach (JsonNode? edge in earnedDropRewardEdges)
                {
                    if (DateTimeOffset.TryParse(edge?["node"]?["earnedAt"]?.GetValue<string>(), out DateTimeOffset earnedAt) &&
                        (oldestEarnedAt == null || earnedAt < oldestEarnedAt))
                        oldestEarnedAt = earnedAt;
                }

                AppLogger.Debug("TwitchDrops", $"Claim sources: earnedEntries={earnedDropRewardEdges.Count} oldestEarnedAt={oldestEarnedAt?.ToString("u") ?? "n/a"} historyBenefits={lastAwardedByBenefitId.Count}");

                // Create a new list with updated campaigns
                List<DropsCampaign> updatedResult = new List<DropsCampaign>();

                foreach (DropsCampaign dropCampaign in result)
                {
                    // Find matching progress for this campaign (in-progress data)
                    JsonObject? matchingProgress = dropCampaignsInProgress.OfType<JsonObject>().FirstOrDefault(c => c["id"]?.GetValue<string>() == dropCampaign.Id);

                    JsonArray? timeBasedDropsProgress = matchingProgress?["timeBasedDrops"]?.AsArray();

                    // Prepare updated rewards list for this campaign
                    List<DropsReward> updatedRewardsForThisCampaign = new List<DropsReward>();

                    foreach (DropsReward reward in dropCampaign.Rewards)
                    {
                        DropsReward updatedReward = reward; // Start with original
                        bool hasInProgressRecord = false;

                        // 1. Apply in-progress data if available (progress minutes + claim status)
                        if (timeBasedDropsProgress != null)
                        {
                            JsonObject? matchingDropProgress = timeBasedDropsProgress.OfType<JsonObject>()
                                .FirstOrDefault(d => d["id"]?.GetValue<string>() == reward.Id);

                            if (matchingDropProgress != null)
                            {
                                hasInProgressRecord = true;
                                int progressMinutes = matchingDropProgress["self"]?["currentMinutesWatched"]?.GetValue<int>() ?? reward.ProgressMinutes;
                                bool isClaimed = matchingDropProgress["self"]?["isClaimed"]?.GetValue<bool>() ?? reward.IsClaimed;

                                updatedReward = updatedReward with
                                {
                                    ProgressMinutes = progressMinutes,
                                    IsClaimed = isClaimed
                                };
                            }
                        }

                        // 2. Apply earnedDropRewards (completed drops) - these mark rewards as claimed via DropInstanceId
                        JsonObject? matchingEarnedDrop = earnedDropRewardEdges.OfType<JsonObject>()
                            .Select(edge => edge["node"]?.AsObject())
                            .FirstOrDefault(node =>
                                node?["item"]?["id"]?.GetValue<string>() == reward.DropInstanceId &&
                                node?["status"]?.GetValue<string>() == "CLAIMED");

                        // Diagnostics only (no behaviour change): record which earned entry the benefit id matched and
                        // whether it belongs to this campaign, so recurring benefits that look claimed can be traced.
                        AppLogger.Debug(
                            "TwitchDrops",
                            $"Reward id check. campaignId={dropCampaign.Id} campaign='{dropCampaign.Name}' dropId={reward.Id} " +
                            $"benefitId={reward.DropInstanceId} inProgressClaimed={updatedReward.IsClaimed} " +
                            $"earnedMatch={(matchingEarnedDrop != null)}");

                        if (matchingEarnedDrop != null &&
                            EarnedRewardMatcher.IsClaimedByEarnedEntries(reward, dropCampaign.Id, dropCampaign.Rewards, earnedDropRewardEdges, hasInProgressRecord))
                        {
                            string? earnedCampaignId = matchingEarnedDrop["campaign"]?["id"]?.GetValue<string>();
                            if (!string.Equals(earnedCampaignId, dropCampaign.Id, StringComparison.Ordinal))
                            {
                                AppLogger.Warn(
                                    "TwitchDrops",
                                    $"Earned entry matched by benefit id but belongs to a different campaign. " +
                                    $"currentCampaignId={dropCampaign.Id} campaign='{dropCampaign.Name}' dropId={reward.Id} benefitId={reward.DropInstanceId} " +
                                    $"earnedCampaignId={earnedCampaignId ?? "null"} earnedAt={matchingEarnedDrop["earnedAt"]?.ToString() ?? "null"} " +
                                    $"inProgressClaimedBefore={updatedReward.IsClaimed} progressBefore={updatedReward.ProgressMinutes}/{reward.RequiredMinutes}");
                            }

                            // This reward has been fully claimed via a game event drop
                            updatedReward = updatedReward with
                            {
                                IsClaimed = true,
                                ProgressMinutes = reward.RequiredMinutes // Mark as fully completed
                            };
                        }

                        if (reward.IsBadge && !updatedReward.IsClaimed && claimedBenefitIds.Contains(reward.DropInstanceId))
                        {
                            updatedReward = updatedReward with
                            {
                                IsClaimed = true,
                                ProgressMinutes = reward.RequiredMinutes
                            };
                        }

                        // 3. A fully claimed campaign leaves "dropCampaignsInProgress", and its claims fall off
                        // "earnedDropRewards" once ~150 newer ones exist. Twitch then tracks no progress for it, so
                        // without this the drop looks brand new and gets mined and "claimed" over and over.
                        if (!updatedReward.IsClaimed &&
                            EarnedRewardMatcher.IsClaimedByAwardHistory(reward, dropCampaign, lastAwardedByBenefitId, hasInProgressRecord, oldestEarnedAt))
                        {
                            AppLogger.Debug(
                                "TwitchDrops",
                                $"Reward already awarded during this campaign per claim history. campaignId={dropCampaign.Id} " +
                                $"campaign='{dropCampaign.Name}' dropId={reward.Id} benefitId={reward.DropInstanceId}");

                            updatedReward = updatedReward with
                            {
                                IsClaimed = true,
                                ProgressMinutes = reward.RequiredMinutes
                            };
                        }

                        // 4. Twitch's inventory confirmed this drop as earned and then accepted its claim earlier in this
                        // session; keep it claimed even if the inventory is slow to show it.
                        if (!updatedReward.IsClaimed && gql.WasClaimAccepted(dropCampaign.Id, reward.Id))
                        {
                            AppLogger.Warn(
                                "TwitchDrops",
                                $"Reward was claimed this session but Twitch's inventory does not report it; keeping it claimed. " +
                                $"campaignId={dropCampaign.Id} campaign='{dropCampaign.Name}' dropId={reward.Id} benefitId={reward.DropInstanceId}");

                            updatedReward = updatedReward with
                            {
                                IsClaimed = true,
                                ProgressMinutes = reward.RequiredMinutes
                            };
                        }

                        updatedRewardsForThisCampaign.Add(updatedReward);
                    }

                    // Create new campaign with updated rewards
                    DropsCampaign updatedCampaign = dropCampaign with
                    {
                        Rewards = updatedRewardsForThisCampaign.AsReadOnly()
                    };

                    updatedResult.Add(updatedCampaign);
                }

                updatedResult.AddRange(rewardCampaigns);

                // Return the new list
                AppLogger.Debug("TwitchDrops", $"Active campaigns fetched successfully. count={updatedResult.Count} (rewardCampaigns={rewardCampaigns.Count})");
                return updatedResult.AsReadOnly();
            }
            catch (Exception ex)
            {
                // An empty list would read as "Twitch offers nothing" and wipe the inventory; the caller keeps the last list.
                AppLogger.Error("TwitchDrops", "Fetching active campaigns failed.", ex);
                throw;
            }
        }

        /// <summary>
        /// Gets why Twitch would not credit watch time for a campaign on the dashboard, or <see langword="null"/> when it does:
        /// it has to be active, and its game account linked (campaigns that link to Twitch itself, e.g. chat badges, need none).
        /// </summary>
        private static string? GetUnavailableReason(JsonObject campaign)
        {
            string? status = campaign["status"]?.GetValue<string>();
            if (status != "ACTIVE")
                return $"status={status ?? "null"}";

            bool isConnected = (campaign["self"] as JsonObject)?["isAccountConnected"]?.GetValue<bool>() == true;
            return isConnected || LinksToTwitchItself(campaign)
                ? null
                : $"self={campaign["self"]?.ToJsonString() ?? "null"}";
        }

        /// <summary>
        /// Reads which campaigns a <c>ViewerDropsDashboard</c> response currently offers this account. Either set is
        /// <see langword="null"/> when Twitch did not answer that field, which says nothing about its campaigns.
        /// </summary>
        public static (IReadOnlySet<string>? Drops, IReadOnlySet<string>? Rewards) ReadListedCampaignIds(JsonObject? dashboard)
        {
            JsonNode? data = dashboard?["data"];

            return (
                Ids((data?["currentUser"] as JsonObject)?["dropCampaigns"], c => GetUnavailableReason(c) == null && HasStarted(c["startAt"])),
                Ids(data?["rewardCampaignsAvailableToUser"], c => HasStarted(c["startsAt"])));

            // Twitch can list a campaign ahead of its start; it only counts from then on, so its start is noticed.
            static bool HasStarted(JsonNode? startsAt) =>
                !DateTimeOffset.TryParse(startsAt?.GetValue<string>(), out DateTimeOffset start) || start <= DateTimeOffset.Now;

            static IReadOnlySet<string>? Ids(JsonNode? list, Func<JsonObject, bool> isOffered) => list is JsonArray campaigns
                ? campaigns.OfType<JsonObject>().Where(isOffered).Select(c => c["id"]?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : null;
        }

        // Repeat counts per reward group id, learned once per session; they do not change while a campaign runs.
        private readonly Dictionary<string, int> _repeatTimesByGroupId = [];
        private bool _repeatRulesAttempted;

        // Reward groups Twitch says this account does not meet the preconditions of.
        private readonly HashSet<string> _lockedGroupIds = [];

        // Windows a group needs before it pays out, for groups that only do so after all of them.
        private readonly Dictionary<string, int> _windowsToEarnByGroupId = [];

        // The rewards inside each reward group's pool (e.g. the six GTA VI chain badges behind "GTA DVD Chest"), learned with the repeat counts.
        private readonly Dictionary<string, List<PoolReward>> _poolRewardsByGroupId = [];

        private sealed record PoolReward(string Id, string Name, string? ImageUrl, bool IsBadge, bool IsEmote);

        /// <summary>
        /// Builds the viewer's open reward campaigns from the dashboard's <c>rewardCampaignsAvailableToUser</c> and the
        /// <c>ViewerRewardDropInventory</c> progress. Only watch-time reward groups are listed; groups that need a paid
        /// subscription can't be earned by watching and are left out. Failures return an empty list.
        /// </summary>
        private async Task<List<DropsCampaign>> GetRewardCampaignsAsync(JsonObject dashboardResponse, CancellationToken ct)
        {
            try
            {
                JsonArray? available = dashboardResponse["data"]?["rewardCampaignsAvailableToUser"]?.AsArray();

                // Twitch often times this field out (null, with a "service timeout" error) while the rest of the dashboard
                // is fine; an empty list is a real answer, null is not, so ask again a few times before giving up.
                for (int attempt = 1; available == null && attempt <= 3; attempt++)
                {
                    AppLogger.Warn("TwitchDrops", $"Reward campaigns missing from the dashboard (Twitch timed out); retrying {attempt}/3.");
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
                    available = await gql.QueryAvailableRewardCampaignsAsync(ct);
                }

                if (available == null || available.Count == 0)
                    return [];

                JsonObject? progress = await gql.QueryRewardCampaignProgressAsync(ct);
                JsonArray inProgress = progress?["data"]?["currentUser"]?["inventory"]?["viewerRewardDropCampaignsInProgress"]?.AsArray() ?? [];

                await LearnRepeatRulesAsync(available, ct);

                List<DropsCampaign> result = [];
                foreach (JsonObject campaign in available.OfType<JsonObject>())
                {
                    DropsCampaign? parsed = ParseRewardCampaign(
                        campaign,
                        inProgress.OfType<JsonObject>().FirstOrDefault(c => c["id"]?.GetValue<string>() == campaign["id"]?.GetValue<string>()),
                        _repeatTimesByGroupId,
                        _poolRewardsByGroupId,
                        _lockedGroupIds,
                        _windowsToEarnByGroupId);

                    if (parsed != null)
                        result.Add(parsed);
                }

                AppLogger.Debug("TwitchDrops", $"Reward campaigns: available={available.Count}, listed={result.Count}, inProgress={inProgress.Count}");
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Warn("TwitchDrops", $"Reading reward campaigns failed; continuing without them. {ex.Message}");
                return [];
            }
        }

        /// <summary>
        /// The dashboard names a reward group's chest only (e.g. "GTA DVD Chest"), and a campaign the viewer has not started
        /// carries no repeat rules (a "60 minutes on 6 days" reward would look like a plain 60 minute one). Twitch's own
        /// per-campaign operations hold both, so they are replayed once per session when a watch-time group exists.
        /// </summary>
        private async Task LearnRepeatRulesAsync(JsonArray available, CancellationToken ct)
        {
            if (_repeatRulesAttempted)
                return;

            bool needsRules = available.OfType<JsonObject>().Any(c =>
                (c["rewardGroups"]?.AsArray() ?? []).OfType<JsonObject>().Any(g =>
                    (g["unlockRequirements"]?["minuteWatchedGoal"]?.GetValue<int>() ?? 0) > 0 &&
                    (g["unlockRequirements"]?["subsGoal"]?.GetValue<int>() ?? 0) == 0));

            if (!needsRules)
                return;

            _repeatRulesAttempted = true;
            // Only campaigns with a watch-time group have a per-campaign operation worth capturing (each costs a page load).
            List<string> campaignIds = available.OfType<JsonObject>()
                .Where(c => (c["rewardGroups"]?.AsArray() ?? []).OfType<JsonObject>().Any(g =>
                    (g["unlockRequirements"]?["minuteWatchedGoal"]?.GetValue<int>() ?? 0) > 0 &&
                    (g["unlockRequirements"]?["subsGoal"]?.GetValue<int>() ?? 0) == 0))
                .Select(c => c["id"]?.GetValue<string>()).OfType<string>().ToList();
            JsonObject? rules = await gql.QueryRewardCampaignRulesAsync(campaignIds, ct);
            if (rules == null)
                return;

            foreach (JsonObject campaign in rules.Select(p => p.Value).OfType<JsonObject>())
            {
                foreach (JsonObject group in (campaign["rewardGroups"]?.AsArray() ?? []).OfType<JsonObject>())
                {
                    string? groupId = group["id"]?.GetValue<string>();
                    if (groupId == null)
                        continue;

                    // Some groups need something first (Pokemon Evolutions: the earlier badge, equipped); without it Twitch
                    // counts no watch time for them.
                    AppLogger.Info("RewardGroup", $"RULES '{campaign["name"]}' group={groupId} self={group["self"]?.ToJsonString() ?? "null"} track={group["track"]?.ToJsonString() ?? "null"} lane={group["lane"]?.ToJsonString() ?? "null"} criteria={group["progressCriteria"]?.ToJsonString() ?? "null"}");
                    if (group["self"] is JsonObject self &&
                        !CanEarnByWatching(self, group["progressCriteria"]?["requirements"]?["minutesWatched"]?.GetValue<int>() ?? 0))
                        _lockedGroupIds.Add(groupId);

                    int times = group["progressCriteria"]?["repeatableConfig"]?["repeatableTimes"]?.GetValue<int>() ?? 0;
                    if (times > 1)
                        _repeatTimesByGroupId[groupId] = times;

                    _windowsToEarnByGroupId[groupId] = RewardCampaignPoolGrants.ReadWindowsToEarn(group);

                    List<PoolReward> pool = [];
                    foreach (JsonObject reward in (group["rewards"]?.AsArray() ?? []).OfType<JsonObject>())
                    {
                        foreach (JsonObject item in (reward["pool"]?["rewards"]?.AsArray() ?? []).OfType<JsonObject>())
                        {
                            string? itemId = item["id"]?.GetValue<string>();
                            string? itemName = item["name"]?.GetValue<string>();
                            if (itemId == null || string.IsNullOrWhiteSpace(itemName))
                                continue;

                            string? type = item["distributionType"]?.GetValue<string>();
                            pool.Add(new PoolReward(itemId, itemName, item["thumbnailURL"]?.GetValue<string>(), type == "BADGE", type == "EMOTE"));
                        }
                    }

                    if (pool.Count > 0)
                        _poolRewardsByGroupId[groupId] = pool;
                }
            }

            AppLogger.Debug("TwitchDrops", $"Learned repeat rules for {_repeatTimesByGroupId.Count} and pool rewards for {_poolRewardsByGroupId.Count} reward group(s).");
        }

        /// <summary>
        /// Whether watching can earn a reward group for this account, going by the state Twitch reports for it: its
        /// preconditions have to be met, and it must not have counted far past the goal without granting anything. The
        /// Pokémon Holiday Collection's paid badges do the latter: Twitch lists them as 20 minutes of watch time only.
        /// </summary>
        private static bool CanEarnByWatching(JsonObject self, int requiredMinutes)
        {
            if (self["hasPreconditionsMet"]?.GetValue<bool>() == false)
                return false;

            // A normal group stops counting at its goal, so twice the goal leaves room for a grant that is a little late.
            return requiredMinutes <= 0
                || self["status"]?.GetValue<string>() == "CLAIMED"
                || (self["grantCount"]?.GetValue<int>() ?? 0) > 0
                || (self["currentMinutesWatched"]?.GetValue<int>() ?? 0) < requiredMinutes * 2;
        }

        private static DropsCampaign? ParseRewardCampaign(JsonObject campaign, JsonObject? progress, IReadOnlyDictionary<string, int> learnedRepeatTimes, IReadOnlyDictionary<string, List<PoolReward>> learnedPools, IReadOnlySet<string> lockedGroupIds, IReadOnlyDictionary<string, int> learnedWindows)
        {
            string id = campaign["id"]?.GetValue<string>() ?? "";
            string name = campaign["name"]?.GetValue<string>() ?? "Reward campaign";

            if (!DateTimeOffset.TryParse(campaign["startsAt"]?.GetValue<string>(), out DateTimeOffset startsAt) ||
                !DateTimeOffset.TryParse(campaign["endsAt"]?.GetValue<string>(), out DateTimeOffset endsAt))
                return null;

            // The progress response carries each group's viewer state and, once started, its repeat rules.
            Dictionary<string, JsonObject> progressGroups = (progress?["rewardGroups"]?.AsArray() ?? [])
                .OfType<JsonObject>()
                .Where(g => g["id"] != null)
                .ToDictionary(g => g["id"]!.GetValue<string>(), g => g);

            string? summary = campaign["summary"]?.GetValue<string>();

            // Groups that need subs, turbo subs or events can never be earned by watching.
            bool hasUnwatchableGroup = (campaign["rewardGroups"]?.AsArray() ?? []).OfType<JsonObject>().Any(g =>
                g["unlockRequirements"] is JsonObject r
                && ((r["subsGoal"]?.GetValue<int>() ?? 0) > 0
                    || (r["turboSubsGoal"]?.GetValue<int>() ?? 0) > 0
                    || (r["eventTriggerGoal"]?.GetValue<int>() ?? 0) > 0));

            // Twitch words and structures these campaigns differently each time; the log has to show what this one looked like.
            AppLogger.Info("TwitchDrops", $"Reward campaign '{name}' ({id}) ends={endsAt:u} summary={summary?.ReplaceLineEndings(" / ") ?? "none"} groups=[" +
                string.Join("; ", (campaign["rewardGroups"]?.AsArray() ?? []).OfType<JsonObject>().Select(g =>
                    $"{g["id"]} requires={g["unlockRequirements"]?.ToJsonString() ?? "null"} rewards={string.Join("/", (g["rewards"]?.AsArray() ?? []).Select(r => r?["name"]))}")) + "]");

            List<DropsReward> rewards = [];
            foreach (JsonObject group in (campaign["rewardGroups"]?.AsArray() ?? []).OfType<JsonObject>())
            {
                JsonObject? requirements = group["unlockRequirements"]?.AsObject();
                int minutes = requirements?["minuteWatchedGoal"]?.GetValue<int>() ?? 0;
                int subs = requirements?["subsGoal"]?.GetValue<int>() ?? 0;
                int turboSubs = requirements?["turboSubsGoal"]?.GetValue<int>() ?? 0;
                int events = requirements?["eventTriggerGoal"]?.GetValue<int>() ?? 0;

                // Only plain watch-time groups can be earned by watching.
                if (minutes <= 0 || subs > 0 || turboSubs > 0 || events > 0)
                    continue;

                string groupId = group["id"]?.GetValue<string>() ?? "";
                progressGroups.TryGetValue(groupId, out JsonObject? progressGroup);
                JsonObject? self = progressGroup?["self"]?.AsObject();
                if (self != null ? !CanEarnByWatching(self, minutes) : lockedGroupIds.Contains(groupId))
                {
                    AppLogger.Info("TwitchDrops", $"Reward campaign '{name}': group {groupId} needs more than watching (a purchase, or another badge first); not listed.");
                    continue;
                }

                JsonObject? repeat = progressGroup?["progressCriteria"]?["repeatableConfig"]?.AsObject();

                JsonObject? reward = group["rewards"]?.AsArray().OfType<JsonObject>().FirstOrDefault();
                string rewardName = reward?["name"]?.GetValue<string>() ?? name;

                // A capstone reward (the Golden Iguana) is unlocked by earning every other reward. When some of those need
                // subs, it can never be reached by watching, whatever minutes Twitch lists for it.
                if (hasUnwatchableGroup && RewardCampaignCategories.IsUnlockedByOtherRewards(summary, rewardName))
                {
                    AppLogger.Info("TwitchDrops", $"Reward campaign '{name}': '{rewardName}' is unlocked by other rewards, not by watching; not tracked.");
                    continue;
                }

                int repeatTimes = repeat?["repeatableTimes"]?.GetValue<int>() ?? learnedRepeatTimes.GetValueOrDefault(groupId);
                string repeatSuffix = repeatTimes > 1 ? $" (x{repeatTimes} days)" : "";

                bool claimed = self?["status"]?.GetValue<string>() == "CLAIMED";
                int watched = self?["currentMinutesWatched"]?.GetValue<int>() ?? 0;
                int progressMinutes = claimed ? minutes : Math.Min(watched, minutes);

                // A chest is a pool of the actual rewards (e.g. six chain badges); list those instead of the chest.
                if (learnedPools.TryGetValue(groupId, out List<PoolReward>? pool) && pool.Count > 0)
                {
                    int windowsToEarn = Math.Max(RewardCampaignPoolGrants.ReadWindowsToEarn(progressGroup), learnedWindows.GetValueOrDefault(groupId, 1));
                    int grantCount = self?["grantCount"]?.GetValue<int>() ?? 0;

                    for (int index = 0; index < pool.Count; index++)
                    {
                        PoolReward item = pool[index];
                        (bool itemClaimed, int itemProgress, DateTimeOffset? availableAt) = RewardCampaignPoolGrants.Resolve(
                            index, grantCount, watched, minutes, claimed, RewardCampaignPoolGrants.ReadWindowExpiry(self), windowsToEarn);

                        rewards.Add(new DropsReward(
                            Id: $"{groupId}:{item.Id}",
                            Name: item.Name + repeatSuffix,
                            ImageUrl: item.ImageUrl,
                            RequiredMinutes: minutes,
                            ProgressMinutes: itemProgress,
                            IsClaimed: itemClaimed,
                            AvailableAt: availableAt,
                            IsBadge: item.IsBadge,
                            IsEmote: item.IsEmote,
                            IsRepeating: true,
                            WindowsToEarn: windowsToEarn,
                            WindowsDone: Math.Min(grantCount, windowsToEarn)));
                    }

                    continue;
                }

                rewards.Add(new DropsReward(
                    Id: groupId,
                    Name: rewardName + repeatSuffix,
                    ImageUrl: reward?["thumbnailImage"]?["image1xURL"]?.GetValue<string>() ?? reward?["bannerImage"]?["image1xURL"]?.GetValue<string>(),
                    RequiredMinutes: minutes,
                    ProgressMinutes: progressMinutes,
                    IsClaimed: claimed,
                    IsRepeating: repeatTimes > 1));
            }

            if (rewards.Count == 0)
            {
                AppLogger.Debug("TwitchDrops", $"Skipped reward campaign '{name}' ({id}): no watch-time rewards this account can earn.");
                return null;
            }

            JsonObject? game = campaign["game"]?.AsObject();
            string brand = campaign["brand"]?.GetValue<string>() ?? "";
            IReadOnlyList<string> categories = RewardCampaignCategories.Parse(summary);
            IReadOnlyList<string> streamerUrls = RewardCampaignStreamers.ParseUrls(summary);

            AppLogger.Info("TwitchDrops", $"Listed reward campaign '{name}' ({id}) game={game?["displayName"]?.GetValue<string>() ?? "none"} categories=[{string.Join(", ", categories)}] streamers=[{string.Join(", ", streamerUrls)}] " +
                $"rewards=[{string.Join("; ", rewards.Select(r => $"{r.Name} {r.ProgressMinutes}/{r.RequiredMinutes} of {r.WindowsToEarn} window(s){(r.IsClaimed ? " done" : r.IsWaiting ? $" waiting until {r.AvailableAt?.ToLocalTime():ddd HH:mm}" : string.Empty)}"))}]");

            return new DropsCampaign(
                Id: id,
                Name: name,
                Slug: game?["slug"]?.GetValue<string>() ?? "",
                GameId: game?["id"]?.GetValue<string>(),
                GameName: game?["displayName"]?.GetValue<string>() ?? (string.IsNullOrWhiteSpace(brand) ? "Twitch" : brand),
                GameImageUrl: campaign["image"]?["image1xURL"]?.GetValue<string>(),
                StartsAt: startsAt,
                EndsAt: endsAt,
                Rewards: rewards.AsReadOnly(),
                Platform: Platform.Twitch,
                ConnectUrls: streamerUrls,
                IsGeneralDrop: false,
                IsRewardCampaign: true,
                ParticipatingCategories: categories,
                CategoryHint: categories.Count == 0 ? RewardCampaignCategories.ParseHint(summary) : null);
        }

        /// <summary>
        /// True when the campaign needs no external game account: its account link is missing or points at twitch.tv
        /// itself. Event and badge campaigns (e.g. The Streamer Awards in Special Events / IRL / Just Chatting) link to a
        /// twitch.tv page, not a game's own site, and never report an account as connected.
        /// </summary>
        private static bool LinksToTwitchItself(JsonObject campaign)
        {
            string? linkUrl = campaign["accountLinkURL"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(linkUrl))
                return true;

            // Only twitch.tv and www.twitch.tv count (any path); subdomains such as id.twitch.tv are OAuth sign-ins for a game's own site.
            return Uri.TryCreate(linkUrl, UriKind.Absolute, out Uri? uri) &&
                   (uri.Host.Equals("twitch.tv", StringComparison.OrdinalIgnoreCase) ||
                    uri.Host.Equals("www.twitch.tv", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Collects every game the dashboard response mentions, wherever it sits (drop campaigns, reward campaigns,
        /// benefits), so games Twitch only lists outside <c>dropCampaigns</c> are still offered in the game filter.
        /// </summary>
        private static List<(string Slug, string Name)> CollectKnownGames(JsonNode? dashboard)
        {
            List<(string Slug, string Name)> games = [];
            CollectGames(dashboard, games);
            return games;
        }

        private static void CollectGames(JsonNode? node, List<(string Slug, string Name)> games)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["__typename"]?.GetValue<string>() == "Game")
                        AddGame(obj, games);

                    foreach (KeyValuePair<string, JsonNode?> property in obj)
                    {
                        if (property.Key == "game" && property.Value is JsonObject game)
                            AddGame(game, games);

                        CollectGames(property.Value, games);
                    }
                    break;

                case JsonArray array:
                    foreach (JsonNode? item in array)
                        CollectGames(item, games);
                    break;
            }
        }

        private static void AddGame(JsonObject game, List<(string Slug, string Name)> games)
        {
            string? name = game["displayName"]?.GetValue<string>() ?? game["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
                return;

            string slug = game["slug"]?.GetValue<string>() ?? Core.Services.Twitch.Helix.TwitchGameSlugHelper.Slugify(name);
            if (!string.IsNullOrWhiteSpace(slug))
                games.Add((slug.Trim().ToLowerInvariant(), name));
        }

        /// <summary>
        /// Creates a new instance of the DropsCampaign class by extracting campaign details from the specified JSON
        /// object.
        /// </summary>
        /// <remarks>If required fields are missing or invalid in the JSON object, default values are used
        /// for those fields. The method assumes the input follows the expected structure for campaign details as
        /// provided by the data source.</remarks>
        /// <param name="detailedData">A JsonObject containing detailed information about the campaign, including identifiers, game data, time
        /// frames, rewards, and channel information. Must not be null and is expected to follow the expected schema for
        /// campaign details.</param>
        /// <returns>A DropsCampaign object populated with data parsed from the provided JSON object. The returned object
        /// contains campaign metadata, associated rewards, and relevant channel URLs.</returns>
        private static DropsCampaign? ParseCampaignFromDetails(JsonObject detailedData)
        {
            string id = detailedData["id"]?.GetValue<string>() ?? "";
            string name = detailedData["name"]?.GetValue<string>() ?? "Unknown Campaign";

            JsonObject? game = detailedData["game"]?.AsObject();
            string gameName = game?["displayName"]?.GetValue<string>() ?? "Unknown Game";
            string? gameImage = detailedData?["imageURL"]?.GetValue<string>();

            DateTimeOffset startsAt = DateTimeOffset.Parse(detailedData?["startAt"]?.GetValue<string>() ?? DateTimeOffset.UtcNow.ToString("o"));
            DateTimeOffset endsAt = DateTimeOffset.Parse(detailedData?["endAt"]?.GetValue<string>() ?? startsAt.AddDays(7).ToString("o"));

            List<string> connectUrls = new List<string>();

            JsonObject? allow = detailedData?["allow"]?.AsObject();
            JsonArray? channels = allow?["channels"]?.AsArray();

            bool isGeneralDrop = false;
            string slug = game?["slug"]?.GetValue<string>() ?? "Unknown Game";
            string? gameId = game?["id"]?.GetValue<string>();

            if (channels != null)
            {
                foreach (JsonObject channel in channels.OfType<JsonObject>())
                {
                    string? url = channel?["name"]?.GetValue<string>();
                    url = url != null ? $"https://www.twitch.tv/{url}" : null;

                    if (url != null)
                        connectUrls.Add(url);
                }
            }
            else
            {
                connectUrls.Add($"https://www.twitch.tv/directory/category/{slug}?filter=drops&sort=VIEWER_COUNT");
                isGeneralDrop = true;
            }

            List<DropsReward> rewards = new List<DropsReward>();
            JsonArray? timeBasedDrops = detailedData?["timeBasedDrops"]?.AsArray();

            if (timeBasedDrops != null && timeBasedDrops.Count > 0)
            {
                foreach (JsonObject drop in timeBasedDrops.OfType<JsonObject>())
                {
                    string dropId = drop["id"]?.GetValue<string>() ?? "";
                    int requiredMinutes = drop["requiredMinutesWatched"]?.GetValue<int>() ?? 0;
                    int requiredSubs = drop["requiredSubs"]?.GetValue<int>() ?? 0;

                    int currentMinutes = 0;
                    bool isClaimed = false;

                    JsonArray? benefitEdges = drop["benefitEdges"]?.AsArray();
                    if (benefitEdges == null || benefitEdges.Count == 0)
                        continue;

                    foreach (JsonObject benefitEdge in benefitEdges.OfType<JsonObject>())
                    {
                        JsonObject? benefit = benefitEdge["benefit"]?.AsObject();
                        if (benefit == null)
                            continue;

                        string? benefitId = benefit["id"]?.GetValue<string>();
                        if (benefitId == null)
                            continue;

                        string rewardName = benefit["name"]?.GetValue<string>()
                                            ?? drop["name"]?.GetValue<string>()
                                            ?? "Unknown Reward";

                        string rewardImage = benefit["imageAssetURL"]?.GetValue<string>() ?? "";

                        // A drop that also needs subscriptions is never earned by watching alone.
                        if (requiredMinutes > 0 && requiredSubs == 0)
                            rewards.Add(new DropsReward(
                                Id: dropId,
                                Name: rewardName,
                                ImageUrl: rewardImage,
                                RequiredMinutes: requiredMinutes,
                                ProgressMinutes: currentMinutes,
                                IsClaimed: isClaimed,
                                DropInstanceId: benefitId,
                                IsBadge: benefit["distributionType"]?.GetValue<string>() == "BADGE",
                                IsEmote: benefit["distributionType"]?.GetValue<string>() == "EMOTE"
                            ));
                    }
                }
            }

            // Says why a listed campaign is or isn't mined; Twitch's wording alone ("Sub Reward") does not.
            List<string> subDrops = [.. (timeBasedDrops ?? []).OfType<JsonObject>()
                .Where(d => (d["requiredSubs"]?.GetValue<int>() ?? 0) > 0)
                .Select(d => $"{d["name"]} minutes={d["requiredMinutesWatched"]} subs={d["requiredSubs"]}")];
            if (subDrops.Count > 0)
                AppLogger.Info("TwitchDrops", $"'{name}' ({id}): left out {subDrops.Count} of {timeBasedDrops!.Count} drop(s) that need subscriptions: {string.Join("; ", subDrops)}.");

            DropsCampaign dropCampaign = new DropsCampaign(
                Id: id,
                Name: name,
                Slug: slug,
                GameId: gameId,
                GameName: gameName,
                GameImageUrl: gameImage,
                StartsAt: startsAt,
                EndsAt: endsAt,
                Rewards: rewards.AsReadOnly(),
                Platform: Platform.Twitch,
                ConnectUrls: connectUrls,
                IsGeneralDrop: isGeneralDrop
            );

            // Return null if no rewards
            if (dropCampaign.Rewards.Count == 0)
            {
                AppLogger.Debug("TwitchDrops", $"Skipped '{name}' ({id}): no rewards with required minutes. drops={timeBasedDrops?.Count ?? 0}");
                return null;
            }

            return dropCampaign;
        }
    }
}