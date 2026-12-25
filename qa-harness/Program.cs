using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Core.Enums;
using Core.Interfaces;
using Core.Managers;
using Core.Mining;
using Core.Models;
using Core.Stores;

public class FakeHost : DispatchProxy
{
    protected override object? Invoke(MethodInfo? m, object?[]? a) =>
        m!.ReturnType == typeof(Task) ? Task.CompletedTask : m.ReturnType == typeof(string) ? "qa" : null;
}

static class Program
{
    const BindingFlags F = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
    static object? Call(object o, string name, params object[] args) => o.GetType().GetMethod(name, F)!.Invoke(o, args);
    static int _failed;

    static void Check(string name, object? got, object? want)
    {
        bool ok = Equals(got, want);
        if (!ok) _failed++;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {got ?? "(null)"}{(ok ? "" : $" (want {want ?? "(null)"})")}");
    }

    static DropsCampaign Campaign(string id) => new(id, id, id, null, id, null,
        DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(5),
        [new DropsReward("r-" + id, "reward", null, 60, 0)], Platform.Twitch, [], false);

    static async Task<MiningOrchestratorResult> Run(DropsInventoryManager m, HashSet<string> live)
    {
        IWebViewHost host = DispatchProxy.Create<IWebViewHost, FakeHost>();
        List<DropsCampaign> snapshot = [.. m.ActiveCampaigns];
        return await new MiningOrchestrator().RunAsync(
            snapshot, null, host, null,
            c => Task.FromResult<DropsCampaign?>(c.FirstOrDefault()),
            c => Task.FromResult(live.Contains(c.Id) ? $"https://www.twitch.tv/{c.Id}" : ""),
            _ => Task.FromResult(""),
            (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true),
            _ => Task.CompletedTask, _ => Task.CompletedTask, null, null,
            LastMinedStreamersStore.Shared, (_, _) => { }, (_, _) => { }, (_, _) => false, () => { },
            false, true, null, _ => { }, (_, _) => { },
            c => (bool)Call(m, "IsTwitchCampaignCoolingDown", c)!,
            c => Call(m, "GetTwitchStoppedUntil", c) != null,
            () => snapshot, CancellationToken.None);
    }

    static async Task Tests()
    {
        DropsInventoryManager m = new(new AccountModel { Id = "qa-twitch", Platform = Platform.Twitch });
        DropsCampaign a = Campaign("campA"), b = Campaign("campB");
        m.ActiveCampaigns.Add(a);
        m.ActiveCampaigns.Add(b);
        DropsCampaign Now(string id) => m.ActiveCampaigns.First(c => c.Id == id);

        for (int i = 1; i <= 2; i++)
        {
            Call(m, "MarkTwitchCampaignUntracked", "campA");
            Check($"warning text hidden after {i}", Now("campA").UntrackedWarning, null);
            Check($"after {i}, other campaign live: picks it", (await Run(m, ["campA", "campB"])).Twitch?.Campaign.Id, "campB");
            Check($"after {i}, nothing else live: still watches campA", (await Run(m, ["campA"])).Twitch?.Campaign.Id, "campA");
        }

        // Third time goes through the real absence counter (8 checks), as when the campaign is the only one being watched.
        for (int i = 1; i <= 7; i++)
            Check($"absence check {i} does not restart", Call(m, "NoteTwitchCampaignAbsent", Now("campA")), false);
        Check("absence check 8 restarts selection", Call(m, "NoteTwitchCampaignAbsent", Now("campA")), true);
        DateTime? until = (DateTime?)Call(m, "GetTwitchStoppedUntil", a);
        Check("stopped for 4 hours", Math.Round((until!.Value - DateTime.Now).TotalHours), 4d);
        Check("warning text shown on campA", Now("campA").UntrackedWarning != null, true);
        Console.WriteLine("     text: " + Now("campA").UntrackedWarning);
        Check("no warning on campB", Now("campB").UntrackedWarning, null);
        Check("after 3, other campaign live: picks it", (await Run(m, ["campA", "campB"])).Twitch?.Campaign.Id, "campB");
        MiningOrchestratorResult idle = await Run(m, ["campA"]);
        Check("after 3, nothing else live: watches nothing", idle.Twitch?.Campaign.Id, null);
        Check("status", idle.MinerStatus, "Idle");
        Check("looks again in 15 minutes", Math.Round((idle.NextCheckAt - DateTime.Now).TotalMinutes), 15d);
        m.ActiveCampaigns.Remove(Now("campB"));
        MiningOrchestratorResult only = await Run(m, ["campA"]);
        Check("campA the only campaign: watches nothing", only.Twitch?.Campaign.Id, null);
        Check("campA the only campaign: looks again in 15 minutes", Math.Round((only.NextCheckAt - DateTime.Now).TotalMinutes), 15d);

        // Cooldown over: watched again, warning gone, and one more miss stops it for 6 hours.
        var map = (Dictionary<string, (DateTime Until, int Strikes)>)typeof(DropsInventoryManager).GetField("_twitchUntracked", F)!.GetValue(m)!;
        map["campA"] = (DateTime.Now.AddMinutes(-1), 3);
        Check("cooldown over: watched again", (await Run(m, ["campA"])).Twitch?.Campaign.Id, "campA");
        Call(m, "MarkTwitchCampaignUntracked", "campA");
        Check("4th miss: stopped for 6 hours", Math.Round((((DateTime?)Call(m, "GetTwitchStoppedUntil", a))!.Value - DateTime.Now).TotalHours), 6d);

        // Twitch reporting progress resets the count; so does the user's own choice.
        Call(m, "ClearTwitchCampaignUntracked", "campA");
        Call(m, "MarkTwitchCampaignUntracked", "campA");
        Check("count restarts after Twitch tracks it", Call(m, "GetTwitchStoppedUntil", a), null);
        Call(m, "MarkTwitchCampaignUntracked", "campA");
        Call(m, "MarkTwitchCampaignUntracked", "campA");
        Check("stopped again after 3", Call(m, "GetTwitchStoppedUntil", a) != null, true);
        m.SwitchCampaignCommand.Execute(a);
        Check("mine this instead lifts the stop", Call(m, "GetTwitchStoppedUntil", a), null);
    }

    [STAThread]
    static void Main()
    {
        if (!Environment.ExpandEnvironmentVariables("%APPDATA%").Contains("StreamDropsWork"))
        {
            Console.WriteLine("Refusing to run: APPDATA is not a test folder.");
            return;
        }

        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
        {
            try { await Tests(); }
            catch (Exception ex) { _failed++; Console.WriteLine("FAIL exception: " + ex); }
            Console.WriteLine($"failed={_failed}");
            await Task.Delay(1500); // let the notifications be shown
            Environment.Exit(_failed);
        });
        Dispatcher.Run();
    }
}
