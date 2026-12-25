using Core.Logging;
using Core.Models;
using Core.Stores;

namespace Core.Mining
{
    /// <summary>
    /// Recognises when one account has finished a Twitch open reward campaign, and remembers it.
    /// </summary>
    /// <remarks>
    /// Twitch never says "finished": the campaign just leaves the in-progress list once its reward is granted, which looks
    /// the same as a campaign Twitch never tracked. What tells them apart is that Twitch itself last reported it as
    /// (almost) complete. Rewards that are earned again on several days are left alone, as they are not done after one window.
    /// </remarks>
    public sealed class RewardCampaignCompletion(string accountId, FinishedRewardsStore store)
    {
        // Twitch is asked every two minutes, so its last report can be a few minutes short of the goal.
        private const int LastReportGapMinutes = 5;

        private readonly object _sync = new();
        private readonly Dictionary<string, IReadOnlyList<DropsReward>> _lastReports = new(StringComparer.Ordinal);

        /// <summary>Records what Twitch reports for a reward campaign that is in progress.</summary>
        public void NoteReport(DropsCampaign campaign, IReadOnlyList<DropsReward> serverRewards)
        {
            if (!campaign.IsRewardCampaign)
                return;

            lock (_sync)
                _lastReports[campaign.Id] = serverRewards;

            foreach (DropsReward reward in serverRewards.Where(r => r.IsClaimed && !r.IsRepeating))
                store.Add(accountId, campaign.Id, reward.Id, campaign.EndsAt);
        }

        /// <summary>
        /// Call when Twitch answered but no longer lists the campaign as in progress.
        /// </summary>
        /// <returns><see langword="true"/> when that means it is finished, which is then remembered.</returns>
        public bool NoteAbsent(DropsCampaign campaign)
        {
            IReadOnlyList<DropsReward>? last;
            lock (_sync)
                _lastReports.TryGetValue(campaign.Id, out last);

            if (last is not { Count: > 0 } ||
                last.Any(r => r.IsRepeating || (!r.IsClaimed && r.RequiredMinutes - r.ProgressMinutes > LastReportGapMinutes)))
                return false;

            foreach (DropsReward reward in last)
                store.Add(accountId, campaign.Id, reward.Id, campaign.EndsAt);

            AppLogger.Info("RewardGroup", $"'{campaign.Name}' ({campaign.Id}) left Twitch's in-progress list when it was complete; it is finished.");
            return true;
        }

        /// <summary>
        /// Marks the rewards this account already finished as claimed in a freshly loaded campaign.
        /// </summary>
        public DropsCampaign Restore(DropsCampaign campaign)
        {
            if (!campaign.IsRewardCampaign)
                return campaign;

            List<DropsReward> rewards = [];
            foreach (DropsReward reward in campaign.Rewards)
            {
                if (reward.IsClaimed || !store.Contains(accountId, campaign.Id, reward.Id))
                {
                    rewards.Add(reward);
                }
                else if (reward.ProgressMinutes > 0 || reward.IsRepeating)
                {
                    // Twitch is counting it (again), so it can still be earned.
                    store.Remove(accountId, campaign.Id, reward.Id);
                    rewards.Add(reward);
                }
                else
                {
                    rewards.Add(reward with { IsClaimed = true, ProgressMinutes = reward.RequiredMinutes });
                }
            }

            return campaign with { Rewards = rewards.AsReadOnly() };
        }
    }
}
