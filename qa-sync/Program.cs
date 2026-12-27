using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Core.Enums;
using Core.Interfaces;
using Core.Managers;
using Core.Mining;
using Core.Models;
using Core.Services;
using Core.Services.Mining;
using Core.Services.Mining.Twitch;
using Core.Helpers;
using Core.Stores;

public class Fake : DispatchProxy
{
    public Func<string, object?[]?, object?>? On;
    public List<string> Calls = [];

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        lock (Calls) Calls.Add(m!.Name + ":" + string.Join(",", (a ?? []).Where(x => x is string)));
        object? given = On?.Invoke(m.Name, a);
        Type t = m.ReturnType;
        if (t == typeof(void)) return null;
        if (t == typeof(Task)) return Task.CompletedTask;
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type inner = t.GetGenericArguments()[0];
            object? value = given ?? (inner.IsValueType ? Activator.CreateInstance(inner) : null);
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [value]);
        }
        return given ?? (t.IsValueType ? Activator.CreateInstance(t) : t == typeof(string) ? "" : null);
    }
}

static class Program
{
    const BindingFlags F = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
    static object? Call(object o, string name, params object[] args) => o.GetType().GetMethod(name, F)!.Invoke(o, args);
    static T Get<T>(object o, string name) => (T)o.GetType().GetField(name, F)!.GetValue(o)!;
    static void Set(object o, string name, object? value) => o.GetType().GetField(name, F)!.SetValue(o, value);
    static int _failed;

    static void Check(string name, object? got, object? want)
    {
        bool ok = Equals(got, want);
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {got ?? "(null)"}{(ok ? "" : $" (want {want ?? "(null)"})")}");
    }

    static DropsCampaign Campaign(string id, DateTimeOffset? ends = null, int progress = 0, bool reward = false, bool repeating = false) =>
        new(id, id, id, "1", id, null, DateTimeOffset.Now.AddDays(-1), ends ?? DateTimeOffset.Now.AddDays(60),
            [new DropsReward("r-" + id, "reward", null, 60, progress, IsRepeating: repeating)], Platform.Twitch, [], false, IsRewardCampaign: reward);

    static (T Proxy, Fake Fake) Make<T>() where T : class
    {
        T proxy = DispatchProxy.Create<T, Fake>();
        return (proxy, (Fake)(object)proxy);
    }

    static string Ids(DropsInventoryManager m) => string.Join(",", m.ActiveCampaigns.Select(c => c.Id).Order());

    static JsonObject Dashboard(string[]? drops, string[]? rewards, string status = "ACTIVE", bool linked = true)
    {
        JsonArray List(string[] ids) => [.. ids.Select(i => (JsonNode)new JsonObject
        {
            ["id"] = i, ["name"] = i, ["status"] = status, ["accountLinkURL"] = "https://game.example",
            ["self"] = new JsonObject { ["isAccountConnected"] = linked }
        })];
        return new JsonObject { ["data"] = new JsonObject
        {
            ["currentUser"] = new JsonObject { ["dropCampaigns"] = drops == null ? null : List(drops) },
            ["rewardCampaignsAvailableToUser"] = rewards == null ? null : List(rewards)
        } };
    }

    static async Task Expiry()
    {
        DropsInventoryManager m = new(new AccountModel { Id = "qa-expiry", Platform = Platform.Twitch });
        List<string> statuses = [];
        m.MinerStatusChanged += s => { lock (statuses) statuses.Add(s); };
        (IGqlService gql, Fake g) = Make<IGqlService>();
        g.On = (n, _) => n == "ClaimDropAsync" ? true : null;

        m.UpdateCampaigns([Campaign("ending", DateTimeOffset.Now.AddSeconds(4)), Campaign("staying"), Campaign("already", DateTimeOffset.Now.AddSeconds(-1))], gql, startMining: false);
        Check("ended campaign is not listed on load", Ids(m), "ending,staying");
        ActiveCampaignSelectionContext sel = Get<ActiveCampaignSelectionContext>(m, "_selection");
        sel.CurrentTwitchCampaign = m.ActiveCampaigns.First(c => c.Id == "ending");
        await Task.Delay(8000);
        Check("campaign disappears when it ends", Ids(m), "staying");
        Check("mining is re-evaluated because it was the mined one", statuses.Contains("Evaluating"), true);
        Check("the ended campaign is no longer selected", sel.CurrentTwitchCampaign?.Id, null);
        await (Task)Call(m, "ApplyAccountSettingsChangeAsync")!;
        Check("a settings change does not bring it back", Ids(m), "staying");

        lock (statuses) statuses.Clear();
        m.UpdateCampaigns([Campaign("ending2", DateTimeOffset.Now.AddSeconds(3)), Campaign("staying")], gql, startMining: false);
        sel.CurrentTwitchCampaign = m.ActiveCampaigns.First(c => c.Id == "staying");
        await Task.Delay(6000);
        Check("a campaign that is not mined also disappears", Ids(m), "staying");
        Check("and the running stream is left alone", statuses.Count, 0);

        sel.CurrentTwitchCampaign = null;
        m.UpdateCampaigns([Campaign("ready", DateTimeOffset.Now.AddSeconds(3), 60), Campaign("staying")], gql, startMining: false);
        await Task.Delay(8000);
        Check("ended campaign with an earned drop disappears", Ids(m), "staying");
        Check("its earned drop is still claimed, once", g.Calls.Count(c => c.StartsWith("ClaimDropAsync:ready,r-ready")), 1);

        m.UpdateCampaigns([Campaign("only", DateTimeOffset.Now.AddSeconds(2))], gql, startMining: false);
        sel.CurrentTwitchCampaign = m.ActiveCampaigns.First();
        await Task.Delay(6000);
        Check("the last campaign can disappear too", Ids(m), "");
        Check("then the miner is idle", statuses.LastOrDefault(), "Idle");
        m.Dispose();
    }

    static async Task Unlisted()
    {
        DropsInventoryManager m = new(new AccountModel { Id = "qa-unlisted", Platform = Platform.Twitch });
        (IGqlService gql, Fake g) = Make<IGqlService>();
        JsonObject? answer = null;
        g.On = (n, _) => n == "QueryListedCampaignsAsync" ? answer : null;
        m.UpdateCampaigns([Campaign("a"), Campaign("b"), Campaign("r", reward: true)], gql, startMining: false);
        Set(m, "_twitchHost", Make<IWebViewHost>().Proxy);
        Set(m, "_isAuthenticated", true);
        async Task Ask(JsonObject? a) { answer = a; await (Task)Call(m, "CheckListedTwitchCampaignsAsync")!; }

        await Ask(null); await Ask(null);
        Check("no answer removes nothing", Ids(m), "a,b,r");
        await Ask(Dashboard(null, null)); await Ask(Dashboard(null, null));
        Check("an answer without the lists removes nothing", Ids(m), "a,b,r");
        await Ask(Dashboard(["a"], ["r"]));
        Check("one miss removes nothing", Ids(m), "a,b,r");
        await Ask(Dashboard(["a", "b"], ["r"])); await Ask(Dashboard(["a"], ["r"]));
        Check("two misses not in a row remove nothing", Ids(m), "a,b,r");
        await Ask(Dashboard(["a"], ["r"]));
        Check("two misses in a row remove it", Ids(m), "a,r");
        await Ask(Dashboard(["a"], null)); await Ask(Dashboard(["a"], []));
        Check("reward list unanswered, then one miss: kept", Ids(m), "a,r");
        await Ask(Dashboard(["a"], []));
        Check("reward campaign Twitch dropped is removed", Ids(m), "a");
        await Ask(Dashboard(["a"], [], linked: false)); await Ask(Dashboard(["a"], [], linked: false));
        Check("game account unlinked: removed", Ids(m), "");
        m.UpdateCampaigns([Campaign("a")], gql, startMining: false);
        await Ask(Dashboard(["a"], [], "EXPIRED")); await Ask(Dashboard(["a"], [], "EXPIRED"));
        Check("listed but expired: removed", Ids(m), "");
        m.Dispose();
    }

    static async Task Added()
    {
        DropsInventoryManager m = new(new AccountModel { Id = "qa-added", Platform = Platform.Twitch });
        (IGqlService gql, Fake g) = Make<IGqlService>();
        JsonObject? answer = null;
        g.On = (n, _) => n == "QueryListedCampaignsAsync" ? answer : null;
        int loads = 0;
        m.NewCampaignsListed += () => loads++;
        void Load(DropsCampaign[] list, string[]? listed) => m.UpdateCampaigns(list, gql, startMining: false, listedTwitchCampaignIds: listed?.ToHashSet());
        async Task Ask(JsonObject? a) { answer = a; await (Task)Call(m, "CheckListedTwitchCampaignsAsync")!; }
        Load([Campaign("a")], null);
        Set(m, "_twitchHost", Make<IWebViewHost>().Proxy);
        Set(m, "_isAuthenticated", true);

        await Ask(Dashboard(["a", "x"], []));
        Check("without a finished load nothing is new", loads, 0);
        Load([Campaign("a")], ["a", "skipped"]);
        await Ask(Dashboard(["a", "skipped"], [])); await Ask(null); await Ask(Dashboard(null, null));
        Check("same campaigns, or no answer: no load", loads, 0);
        await Ask(Dashboard(["a", "skipped", "new"], []));
        Check("new campaign: load", loads, 1);
        await Ask(Dashboard(["a", "skipped", "new"], []));
        Check("asked once, even if the load fails", loads, 1);
        await Ask(Dashboard(["a", "new"], ["reward"]));
        Check("new reward campaign: load", loads, 2);
        await Ask(Dashboard(["a", "skipped", "new"], ["reward"]));
        Check("one missing from an answer is not new afterwards", loads, 2);
        await Ask(Dashboard(["a", "unlinked"], ["reward"], linked: false));
        Check("game account not linked: no load", loads, 2);
        await Ask(Dashboard(["a", "unlinked"], ["reward"]));
        Check("linked now: load", loads, 3);

        JsonObject Starting(DateTimeOffset at)
        {
            JsonObject d = Dashboard(["a", "soon"], ["soonreward"]);
            d["data"]!["currentUser"]!["dropCampaigns"]![1]!["startAt"] = at.ToString("o");
            d["data"]!["rewardCampaignsAvailableToUser"]![0]!["startsAt"] = at.ToString("o");
            return d;
        }
        await Ask(Starting(DateTimeOffset.Now.AddMinutes(10)));
        Check("listed before its start: no load yet", loads, 3);
        await Ask(Starting(DateTimeOffset.Now.AddMinutes(-1)));
        Check("started: load", loads, 4);

        Load([Campaign("a"), Campaign("b")], ["a", "b"]);
        await Ask(Dashboard(["a"], [])); await Ask(Dashboard(["a"], []));
        Check("removed campaign", Ids(m) + loads, "a4");
        await Ask(Dashboard(["a", "b"], []));
        Check("offered again after its removal: load", loads, 5);

        Load([], []);
        await Ask(Dashboard(["first"], []));
        Check("empty inventory: a new campaign is still noticed", loads, 6);
        Set(m, "_isPaused", true);
        await Ask(Dashboard(["first", "second"], []));
        Check("paused: no load", loads, 6);
        m.Dispose();

        (IGqlService pg, Fake f) = Make<IGqlService>();
        f.On = (n, _) => n == "QueryFullDropsDashboardAsync"
            ? new JsonArray(JsonNode.Parse("""{"data":{"currentUser":{"inventory":{}}}}"""), Dashboard(["off"], ["r"], linked: true))
            : n == "QueryDropCampaignDetailsBatchAsync" ? new Dictionary<string, JsonObject>() : null;
        TwitchDropsProvider provider = new(pg);
        await provider.GetActiveCampaignsAsync(Make<IWebViewHost>().Proxy);
        Check("a load reports what Twitch listed, also what it left out", string.Join(",", (provider.ListedCampaignIds ?? new HashSet<string>()).Order()), "off,r");
    }

    static async Task Named()
    {
        string Urls(string? text) => string.Join(",", RewardCampaignStreamers.ParseUrls(text).Select(u => u.Replace("https://www.twitch.tv/", "")));
        foreach (string login in new[] { "withmayx", "bekyamon", "paracetamor", "vegetta777", "philza", "willyrex" })
            Check("named in Twitch's text", Urls($"While supplies last! Watch 15 minutes of /{login} streaming Minecraft to earn the A Lot\u2019l Warmer reward!"), login);
        Check("any streamer of a category", Urls("While supplies last! Watch 15 minutes of a streamer live in the Minecraft category to earn the Snow Storm reward!"), "");
        Check("Pokemon Holiday text names nobody", Urls("Go to a participating live channel in the following Categories: Pok\u00e9mon FireRed/LeafGreen, Pok\u00e9mon Scarlet/Violet, Animals/Aquariums/Zoos\nWatch 20 minutes over 3 days to open a Great Ball / Watch 20 minutes over 3 days to open a Pok\u00e9 Ball"), "");
        Check("several names and links", Urls("Watch 30 minutes of /one_a, /two or https://www.twitch.tv/Three. See twitch.tv/drops/campaigns or /four."), "one_a,two,three");
        Check("no text", Urls(null), "");

        DropsCampaign named = Campaign("ice", reward: true) with { GameId = "27471", ConnectUrls = ["https://www.twitch.tv/philza"] };
        DropsCampaign open = Campaign("snow", reward: true) with { GameId = "27471" };
        Check("a named campaign does not accept any channel", (named.AcceptsAnyChannel, open.AcceptsAnyChannel), (false, true));
        Check("named without a game or category is still mined", (named with { GameId = null }).HasProgressToMake(true), true);
        Check("without anything to go by it is not", (open with { GameId = null }).HasProgressToMake(true), false);

        Dictionary<string, LiveChannelSnapshot> channels = [];
        (ITwitchHelixService helix, Fake h) = Make<ITwitchHelixService>();
        h.On = (n, a) => n switch
        {
            "GetChannelAsync" => channels.GetValueOrDefault((string)a![0]!),
            "GetLiveLoginsByGameIdsAsync" => (IReadOnlyList<string>)["letshugotv"],
            _ => null
        };
        void Put(string login, bool live, string game) => channels[login] = new LiveChannelSnapshot(login, live, [], null, login, game);
        TwitchLiveChannelApi api = new(helix, () => null, new GeneralDropDiscoveryCache());
        Put("letshugotv", true, "27471"); Put("philza", false, "27471");
        Check("named streamer offline: nobody is watched", await api.SelectBestLiveLoginAsync(named, "letshugotv"), null);
        Check("another streamer does not count for it", await api.IsChannelEligibleAsync("letshugotv", named), false);
        Check("open campaign: anyone in the category", await api.SelectBestLiveLoginAsync(open, null), "letshugotv");
        Put("philza", true, "1");
        Check("named streamer plays another game: not watched", await api.SelectBestLiveLoginAsync(named, null), null);
        Check("but watched when no game is given", await api.SelectBestLiveLoginAsync(named with { GameId = null }, null), "philza");
        Put("philza", true, "27471");
        Check("named streamer live: watched", await api.SelectBestLiveLoginAsync(named, "letshugotv"), "philza");
        Check("and stays eligible", await api.IsChannelEligibleAsync("philza", named), true);
        Check("priority streamer outside the names is skipped", await PriorityStreamerPicker.PickAsync(["letshugotv"], named, _ => Task.FromResult(true)), null);
    }

    static JsonObject Earned(params (string Item, string Campaign, string? Group, string Status, string Type)[] list) => new()
    {
        ["data"] = new JsonObject { ["currentUser"] = new JsonObject { ["inventory"] = new JsonObject
        {
            ["viewerRewardDropCampaignsInProgress"] = new JsonArray(),
            ["earnedDropRewards"] = new JsonObject { ["edges"] = new JsonArray([.. list.Select(e => (JsonNode)new JsonObject { ["node"] = new JsonObject
            {
                ["item"] = new JsonObject { ["id"] = e.Item, ["name"] = e.Item, ["distributionType"] = e.Type },
                ["campaign"] = new JsonObject { ["id"] = e.Campaign }, ["group"] = e.Group == null ? null : new JsonObject { ["id"] = e.Group },
                ["status"] = e.Status, ["earnedAt"] = "2026-12-26T18:00:00Z"
            } })]) }
        } } }
    };

    static async Task EarnedAlready()
    {
        string Done(DropsCampaign c, JsonObject? inventory) => string.Join(",", EarnedRewardCampaigns.MarkEarned(c, EarnedRewardCampaigns.ReadEntries(inventory)).Rewards.Where(r => r.IsClaimed).Select(r => r.Id));
        DropsCampaign snow = Campaign("snow", reward: true);
        Check("earned by campaign and group", Done(snow, Earned(("i", "snow", "r-snow", "CLAIMED", "BADGE"))), "r-snow");
        Check("other group of the campaign: not earned", Done(snow, Earned(("i", "snow", "other", "CLAIMED", "BADGE"))), "");
        Check("other campaign: not earned", Done(snow, Earned(("i", "ice", "r-snow", "CLAIMED", "BADGE"))), "");
        Check("not claimed yet: not earned", Done(snow, Earned(("i", "snow", "r-snow", "PENDING", "BADGE"))), "");
        Check("no group given, one group in the campaign: earned", Done(snow, Earned(("i", "snow", null, "CLAIMED", "BADGE"))), "r-snow");
        DropsCampaign two = snow with { Rewards = [snow.Rewards[0], snow.Rewards[0] with { Id = "second" }] };
        Check("no group given, two groups: unknown", Done(two, Earned(("i", "snow", null, "CLAIMED", "BADGE"))), "");
        DropsCampaign daily = Campaign("daily", reward: true, repeating: true);
        Check("daily raffle entry: can be earned again", Done(daily, Earned(("i", "daily", "r-daily", "CLAIMED", "CODE"))), "");
        Check("badge over several days: earned once", Done(daily, Earned(("i", "daily", "r-daily", "CLAIMED", "BADGE"))), "r-daily");
        DropsCampaign chest = snow with { Rewards = [snow.Rewards[0] with { Id = "g:one" }, snow.Rewards[0] with { Id = "g:two" }] };
        Check("chest: only the reward itself", Done(chest, Earned(("two", "snow", "g", "CLAIMED", "BADGE"))), "g:two");
        Check("normal drops are left alone", Done(Campaign("snow"), Earned(("i", "snow", "r-snow", "CLAIMED", "BADGE"))), "");
        Check("no list, or no answer", Done(snow, new JsonObject { ["data"] = null }) + Done(snow, null), "");

        (IGqlService gql, Fake g) = Make<IGqlService>();
        JsonObject? inventory = Earned();
        g.On = (n, _) => n switch
        {
            "QueryRewardCampaignProgressAsync" => Earned(),
            "QueryInventoryProgressAsync" => inventory ?? throw new InvalidOperationException("qa"),
            _ => null
        };
        async Task<TwitchServerProgress> Ask() => await ServerProgressFetcher.FetchTwitchRewardCampaignProgressAsync(gql, [snow]);
        TwitchServerProgress none = await Ask();
        Check("not in progress, not earned: still untracked", (none.Succeeded, none.Campaigns.Count), (true, 0));
        inventory = null;
        none = await Ask();
        Check("earned list fails: still an answer", (none.Succeeded, none.Campaigns.Count), (true, 0));
        inventory = Earned(("i", "snow", "r-snow", "CLAIMED", "BADGE"));
        Check("earned while mining something else: seen", (await Ask()).Campaigns["snow"].Single().IsClaimed, true);

        DropsInventoryManager m = new(new AccountModel { Id = "qa-earned-" + Guid.NewGuid().ToString("N"), Platform = Platform.Twitch });
        List<string> statuses = [];
        m.MinerStatusChanged += s => { lock (statuses) statuses.Add(s); };
        m.UpdateCampaigns([snow], gql, startMining: false);
        Get<ActiveCampaignSelectionContext>(m, "_selection").CurrentTwitchCampaign = m.ActiveCampaigns.First();
        Get<System.Timers.Timer>(m, "_liveProgressTimer").Start();
        await (Task)Call(m, "VerifyServerProgressAsync")!;
        Check("mined campaign turns out earned: shown as done", m.ActiveCampaigns.Single().AllRewardsClaimed, true);
        Check("not counted as a miss", Get<Dictionary<string, (DateTime Until, int Strikes)>>(m, "_twitchUntracked").Count, 0);
        await Task.Delay(3000);
        Check("and the app moves on", statuses.Contains("Evaluating"), true);
        m.UpdateCampaigns([snow], gql, startMining: false);
        Check("remembered at the next load", m.ActiveCampaigns.Single().AllRewardsClaimed, true);
        m.Dispose();

        DropsReward piplup = new("g:piplup", "Piplup", null, 20, 0, AvailableAt: DateTimeOffset.Now.AddHours(30), IsRepeating: true, WindowsToEarn: 3, WindowsDone: 2);
        Check("days done are shown", piplup.TimeToCompleteText.StartsWith("2 of 3 days done, next at "), true);
        Check("also on the campaign", (snow with { Rewards = [piplup] }).TimeToCompleteText.StartsWith("2 of 3 days done, next at "), true);
        Check("a plain daily reward is unchanged", (piplup with { WindowsToEarn = 1 }).TimeToCompleteText.StartsWith("Daily limit reached, next at "), true);
    }

    static async Task SubDrops()
    {
        (IGqlService gql, Fake g) = Make<IGqlService>();
        JsonObject Drop(string id, int minutes, int subs) => new()
        {
            ["id"] = id, ["name"] = id, ["requiredMinutesWatched"] = minutes, ["requiredSubs"] = subs,
            ["benefitEdges"] = new JsonArray(new JsonObject { ["benefit"] = new JsonObject { ["id"] = "b-" + id, ["name"] = id } })
        };
        JsonObject Details(string id, params JsonNode[] drops) => new()
        {
            ["id"] = id, ["name"] = id, ["startAt"] = "2026-01-01T00:00:00Z", ["endAt"] = "2030-01-01T00:00:00Z",
            ["game"] = new JsonObject { ["id"] = "9", ["slug"] = "tarkov", ["displayName"] = "Tarkov" }, ["timeBasedDrops"] = new JsonArray(drops)
        };
        g.On = (n, _) => n switch
        {
            "QueryFullDropsDashboardAsync" => new JsonArray(JsonNode.Parse("""{"data":{"currentUser":{"inventory":{}}}}"""), Dashboard(["sub", "mixed"], [])),
            "QueryDropCampaignDetailsBatchAsync" => new Dictionary<string, JsonObject>
            {
                ["sub"] = Details("sub", Drop("s1", 15, 5)), ["mixed"] = Details("mixed", Drop("w1", 60, 0), Drop("s2", 60, 1), Drop("s3", 0, 5))
            },
            _ => null
        };
        IReadOnlyList<DropsCampaign> list = await new TwitchDropsProvider(gql).GetActiveCampaignsAsync(Make<IWebViewHost>().Proxy);
        Check("drops that need subs are left out", string.Join(",", list.SelectMany(c => c.Rewards).Select(r => r.Id)), "w1");
    }

    static async Task Hidden()
    {
        DropsInventoryManager m = new(new AccountModel { Id = "qa-hidden", Platform = Platform.Twitch });
        (IGqlService gql, Fake g) = Make<IGqlService>();
        DropsCampaign[] load = [Campaign("bad", progress: 60), Campaign("good")];
        m.UpdateCampaigns(load, gql, startMining: false);
        DropsCampaign Bad() => m.ActiveCampaigns.First(c => c.Id == "bad");
        Call(m, "MarkTwitchCampaignUntracked", "bad");
        Call(m, "MarkTwitchCampaignUntracked", "bad");
        Check("two misses: still listed", Ids(m), "bad,good");
        Get<ActiveCampaignSelectionContext>(m, "_selection").CurrentTwitchCampaign = Bad();
        for (int i = 1; i <= 7; i++) Call(m, "NoteTwitchCampaignAbsent", Bad());
        Check("third miss asks for a switch", Call(m, "NoteTwitchCampaignAbsent", Bad()), true);
        Check("third miss hides it", Ids(m), "good");
        await m.StartMiningStreams(true);
        Check("nothing is claimed for it", g.Calls.Any(c => c.StartsWith("ClaimDropAsync")), false);
        Check("and it is no longer selected", Get<ActiveCampaignSelectionContext>(m, "_selection").CurrentTwitchCampaign?.Id, null);
        m.UpdateCampaigns(load, gql, startMining: false);
        Check("the hourly load keeps it hidden", Ids(m), "good");
        var map = Get<Dictionary<string, (DateTime Until, int Strikes)>>(m, "_twitchUntracked");
        Check("still counted as three misses", map["bad"].Strikes, 3);
        map["bad"] = (DateTime.Now.AddMinutes(-1), 3);
        m.UpdateCampaigns(load, gql, startMining: false);
        Check("listed again after its cooldown", Ids(m), "bad,good");
        Call(m, "MarkTwitchCampaignUntracked", "bad");
        Check("one more miss hides it again", Ids(m), "good");
        m.Dispose();

        IWebViewHost host = Make<IWebViewHost>().Proxy;
        List<DropsCampaign> only = [Campaign("offline")];
        MiningOrchestratorResult idle = await new MiningOrchestrator().RunAsync(only, null, host, null,
            c => Task.FromResult<DropsCampaign?>(c.FirstOrDefault()), _ => Task.FromResult(""), _ => Task.FromResult(""),
            (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true), _ => Task.CompletedTask, _ => Task.CompletedTask, null, null,
            LastMinedStreamersStore.Shared, (_, _) => { }, (_, _) => { }, (_, _) => false, () => { }, false, true, null, _ => { }, (_, _) => { },
            _ => false, _ => false, () => only, CancellationToken.None);
        Check("nobody live: looks again in 15 minutes", Math.Round((idle.NextCheckAt - DateTime.Now).TotalMinutes), 15d);
    }

    static async Task Finished()
    {
        AccountModel account = new() { Id = "qa-finished-" + Guid.NewGuid().ToString("N"), Platform = Platform.Twitch };
        DropsCampaign pets = Campaign("pets", progress: 60, reward: true), days = Campaign("days", progress: 60, reward: true, repeating: true), never = Campaign("never", progress: 60, reward: true);
        (IGqlService gql, Fake g) = Make<IGqlService>();
        g.On = (n, _) => n == "QueryRewardCampaignProgressAsync"
            ? JsonNode.Parse("""{"data":{"currentUser":{"inventory":{"viewerRewardDropCampaignsInProgress":[]}}}}""")
            : null;

        DropsInventoryManager m = new(account);
        RewardCampaignCompletion seen = Get<RewardCampaignCompletion>(m, "_rewardCampaignCompletion");
        seen.NoteReport(pets, [pets.Rewards[0] with { ProgressMinutes = 58 }]);
        seen.NoteReport(days, [days.Rewards[0] with { ProgressMinutes = 58 }]);
        m.UpdateCampaigns([pets, days, never], gql, startMining: false);
        await m.StartMiningStreams(true);
        bool Claimed(DropsInventoryManager x, string id) => x.ActiveCampaigns.First(c => c.Id == id).AllRewardsClaimed;
        Check("complete, then gone from Twitch's list: finished", Claimed(m, "pets"), true);
        Check("needs several days: not finished after one", Claimed(m, "days"), false);
        Check("never tracked by Twitch: not finished", Claimed(m, "never"), false);
        m.Dispose();

        DropsCampaign Fresh(string id) => Campaign(id, reward: true);
        // A new store reading the same file is what a restarted app has.
        FinishedRewardsStore reread = new(Path.Combine(Environment.ExpandEnvironmentVariables("%APPDATA%"), "Stream Drop Collector", "FinishedRewards.json"));
        RewardCampaignCompletion restarted = new(account.Id, reread);
        Check("after a restart it is still finished", restarted.Restore(Fresh("pets")).AllRewardsClaimed, true);
        Check("so it is not mined again", restarted.Restore(Fresh("pets")).HasProgressToMake(true), false);
        Check("other account: not finished", new RewardCampaignCompletion("other", reread).Restore(Fresh("pets")).AllRewardsClaimed, false);
        Check("never tracked one is still mined", restarted.Restore(Fresh("never")).HasProgressToMake(true), true);
        DropsCampaign counting = Fresh("pets") with { Rewards = [Fresh("pets").Rewards[0] with { ProgressMinutes = 5 }] };
        Check("Twitch counts it again: mined again", restarted.Restore(counting).HasProgressToMake(true), true);
        RewardCampaignCompletion half = new("half", reread);
        half.NoteReport(pets, [pets.Rewards[0] with { ProgressMinutes = 30 }]);
        Check("gone at half way: not finished", half.NoteAbsent(pets), false);
    }

    static async Task Provider()
    {
        IWebViewHost host = Make<IWebViewHost>().Proxy;
        (IGqlService gql, Fake g) = Make<IGqlService>();
        g.On = (n, _) => n == "QueryFullDropsDashboardAsync" ? throw new InvalidOperationException("qa") : null;
        bool threw = false;
        try { await new TwitchDropsProvider(gql).GetActiveCampaignsAsync(host); } catch (Exception) { threw = true; }
        Check("a failed load is an error, not an empty list", threw, true);

        JsonObject Group(string id, bool met) => new()
        {
            ["id"] = id, ["unlockRequirements"] = new JsonObject { ["minuteWatchedGoal"] = 20 },
            ["rewards"] = new JsonArray(new JsonObject { ["name"] = id }), ["self"] = new JsonObject { ["hasPreconditionsMet"] = met }
        };
        JsonObject Reward(string id, params JsonNode[] groups) => new()
        {
            ["id"] = id, ["name"] = id, ["startsAt"] = "2026-01-01T00:00:00Z", ["endsAt"] = "2030-01-01T00:00:00Z", ["rewardGroups"] = new JsonArray(groups)
        };
        JsonObject inventory = JsonNode.Parse("""{"data":{"currentUser":{"inventory":{}}}}""")!.AsObject();
        g.On = (n, _) => n switch
        {
            "QueryFullDropsDashboardAsync" => new JsonArray(inventory.DeepClone(), new JsonObject { ["data"] = new JsonObject
            {
                ["currentUser"] = new JsonObject { ["id"] = "1", ["dropCampaigns"] = new JsonArray() },
                ["rewardCampaignsAvailableToUser"] = new JsonArray(Reward("locked", Group("g1", false)), Reward("open", Group("g2", true)), Reward("mixed", Group("g3", false), Group("g4", true)))
            } }),
            "QueryRewardCampaignRulesAsync" => new JsonObject
            {
                ["locked"] = Reward("locked", Group("g1", false)), ["open"] = Reward("open", Group("g2", true)), ["mixed"] = Reward("mixed", Group("g3", false), Group("g4", true))
            },
            _ => null
        };
        IReadOnlyList<DropsCampaign> list = await new TwitchDropsProvider(gql).GetActiveCampaignsAsync(host);
        Check("campaign whose precondition is not met is not listed", string.Join(",", list.Select(c => $"{c.Id}:{c.Rewards.Count}")), "open:1,mixed:1");

        JsonObject Counted(string id, int minutes, int grants) => new()
        {
            ["id"] = id, ["unlockRequirements"] = new JsonObject { ["minuteWatchedGoal"] = 20 }, ["rewards"] = new JsonArray(new JsonObject { ["name"] = id }),
            ["progressCriteria"] = new JsonObject { ["requirements"] = new JsonObject { ["minutesWatched"] = 20 } },
            ["self"] = new JsonObject { ["hasPreconditionsMet"] = true, ["status"] = "IN_PROGRESS", ["currentMinutesWatched"] = minutes, ["grantCount"] = grants }
        };
        JsonObject holiday = Reward("holiday", Counted("paid", 453, 0), Counted("free", 20, 1), Counted("started", 19, 0), Counted("late", 25, 0));
        holiday["summary"] = "Go to a participating live channel in the following Categories: Just Chatting, Art, Pok\u00e9mon GO";
        g.On = (n, _) => n switch
        {
            "QueryFullDropsDashboardAsync" => new JsonArray(inventory.DeepClone(), new JsonObject { ["data"] = new JsonObject
            {
                ["currentUser"] = new JsonObject { ["id"] = "1", ["dropCampaigns"] = new JsonArray() },
                ["rewardCampaignsAvailableToUser"] = new JsonArray(holiday.DeepClone())
            } }),
            "QueryRewardCampaignRulesAsync" => new JsonObject { ["holiday"] = holiday.DeepClone() },
            _ => null
        };
        list = await new TwitchDropsProvider(gql).GetActiveCampaignsAsync(host);
        Check("counted far past the goal without a grant: left out", string.Join(",", list.SelectMany(c => c.Rewards).Select(r => r.Id)), "free,started,late");
        Check("categories read from the other wording", string.Join("|", list[0].ParticipatingCategories ?? []), "Just Chatting|Art|Pok\u00e9mon GO");
        Check("so it can be mined", list[0].HasProgressToMake(true), true);

        DateTimeOffset tomorrow = DateTimeOffset.Now.AddHours(12);
        JsonObject Days(int minutes, int grants) => new()
        {
            ["id"] = "ball", ["unlockRequirements"] = new JsonObject { ["minuteWatchedGoal"] = 20 },
            ["rewards"] = new JsonArray(new JsonObject { ["name"] = "ball", ["pool"] = new JsonObject { ["rewards"] = new JsonArray(new JsonObject { ["id"] = "piplup", ["name"] = "Piplup" }) } }),
            ["progressCriteria"] = new JsonObject
            {
                ["requirements"] = new JsonObject { ["minutesWatched"] = 20 },
                ["repeatableConfig"] = new JsonObject { ["repeatableTimes"] = 3, ["shouldCompleteAllRepeatsToEarn"] = true }
            },
            ["self"] = new JsonObject
            {
                ["hasPreconditionsMet"] = true, ["status"] = "IN_PROGRESS", ["currentMinutesWatched"] = minutes, ["grantCount"] = grants,
                ["currentWindow"] = new JsonObject { ["expiresAt"] = tomorrow.ToString("o") }
            }
        };
        async Task<DropsReward> Piplup(int minutes, int grants)
        {
            JsonObject progress = new() { ["data"] = new JsonObject { ["currentUser"] = new JsonObject { ["inventory"] = new JsonObject
                { ["viewerRewardDropCampaignsInProgress"] = new JsonArray(Reward("holiday", Days(minutes, grants))) } } } };
            g.On = (n, _) => n switch
            {
                "QueryFullDropsDashboardAsync" => new JsonArray(inventory.DeepClone(), new JsonObject { ["data"] = new JsonObject
                {
                    ["currentUser"] = new JsonObject { ["id"] = "1", ["dropCampaigns"] = new JsonArray() },
                    ["rewardCampaignsAvailableToUser"] = new JsonArray(Reward("holiday", Days(minutes, grants)))
                } }),
                "QueryRewardCampaignRulesAsync" => new JsonObject { ["holiday"] = Reward("holiday", Days(minutes, grants)) },
                "QueryRewardCampaignProgressAsync" => progress,
                _ => null
            };
            DropsCampaign loaded = (await new TwitchDropsProvider(gql).GetActiveCampaignsAsync(host)).Single();
            TwitchServerProgress synced = await ServerProgressFetcher.FetchTwitchRewardCampaignProgressAsync(gql, [loaded]);
            DropsReward a = loaded.Rewards.Single(), b = synced.Campaigns["holiday"].Single();
            Check($"load and sync agree ({minutes} min, {grants} day(s))", (a.IsClaimed, a.ProgressMinutes, a.IsWaiting), (b.IsClaimed, b.ProgressMinutes, b.IsWaiting));
            return a;
        }
        DropsReward day1 = await Piplup(20, 1);
        Check("one of three days done: not claimed, waits for the next day", (day1.IsClaimed, day1.IsWaiting), (false, true));
        DropsReward day2 = await Piplup(5, 1);
        Check("second day running: mined", (day2.IsClaimed, day2.IsWaiting, day2.ProgressMinutes), (false, false, 5));
        Check("three days done: claimed", (await Piplup(20, 3)).IsClaimed, true);
        Check("a chest that pays per window is unchanged", RewardCampaignPoolGrants.Resolve(0, 1, 20, 20, false, tomorrow).Claimed, true);
    }

    [STAThread]
    static void Main()
    {
        if (!Environment.ExpandEnvironmentVariables("%APPDATA%").Contains("StreamDropsWork"))
        {
            Console.WriteLine("Refusing to run: APPDATA is not a test folder.");
            return;
        }

        // Loading a saved Settings.json applies its autostart value to the registry entry the installed app shares.
        if (File.Exists(Path.Combine(Environment.ExpandEnvironmentVariables("%APPDATA%"), "Stream Drop Collector", "Settings.json")))
        {
            Console.WriteLine("Refusing to run: use a new, empty APPDATA folder for every run.");
            return;
        }

        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
        {
            foreach (Func<Task> test in new Func<Task>[] { Expiry, Unlisted, Added, Named, EarnedAlready, SubDrops, Hidden, Finished, Provider })
            {
                try { await test(); }
                catch (Exception ex) { _failed++; Console.WriteLine($"FAIL {test.Method.Name} exception: {ex}"); }
            }
            Console.WriteLine($"failed={_failed}");
            Environment.Exit(_failed);
        });
        Dispatcher.Run();
    }
}
