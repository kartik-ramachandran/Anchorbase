using Anchorbase.Api.Data;
using Anchorbase.Api.Realtime;

namespace Anchorbase.Tests;

/// <summary>Background work that looks only where something changed, with a full pass every so often.</summary>
public sealed class SweepTests
{
    [Fact]
    public void Changed_projects_are_known_and_a_lost_link_means_everything()
    {
        var changes = new ChangeNotifier();
        var before = DateTime.UtcNow;
        changes.Notify("p1");
        changes.Notify("p2:topic", wakeAny: false); // A stream signal is not a project change.
        Assert.Equal(["p1"], changes.ChangedSince(before));
        Assert.Empty(changes.ChangedSince(DateTime.UtcNow.AddSeconds(1))!);

        var later = DateTime.UtcNow;
        changes.NotifyAll(); // The link to other servers dropped: anything may have changed there.
        Assert.Null(changes.ChangedSince(later));
    }

    [Fact]
    public void A_sweep_is_full_first_then_since_the_last_pass_then_full_again()
    {
        var sweep = new Sweep(TimeSpan.FromMilliseconds(200));
        Assert.Null(sweep.Next());
        var since = sweep.Next();
        Assert.NotNull(since);
        Assert.True(DateTime.UtcNow - since!.Value < TimeSpan.FromSeconds(1));
        Assert.Null(sweep.Next(forceFull: true));
        Thread.Sleep(250);
        Assert.Null(sweep.Next());
    }
}
