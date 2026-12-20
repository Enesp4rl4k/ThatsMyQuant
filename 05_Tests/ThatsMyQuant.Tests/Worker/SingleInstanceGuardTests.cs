using FluentAssertions;
using ThatsMyQuant.Bot;
using Xunit;

namespace ThatsMyQuant.Tests.Worker;

public class SingleInstanceGuardTests
{
    // Unique per test so parallel runs / a real running bot never share the name. The real
    // Global\ThatsMyQuant.Bot.* names are never used here.
    private static string UniqueName() => $@"Local\TmqTest.{Guid.NewGuid():N}";

    [Fact]
    public void First_acquire_succeeds()
    {
        using var g = SingleInstanceGuard.TryAcquire(UniqueName());
        g.Acquired.Should().BeTrue();
        g.Failure.Should().BeNull();
    }

    [Fact]
    public void Second_acquire_of_same_name_fails_while_first_is_held()
    {
        var name = UniqueName();
        using var first = SingleInstanceGuard.TryAcquire(name);
        using var second = SingleInstanceGuard.TryAcquire(name);
        first.Acquired.Should().BeTrue();
        second.Acquired.Should().BeFalse();
    }

    [Fact]
    public void Different_names_do_not_block_each_other()
    {
        using var a = SingleInstanceGuard.TryAcquire(UniqueName());
        using var b = SingleInstanceGuard.TryAcquire(UniqueName());
        a.Acquired.Should().BeTrue();
        b.Acquired.Should().BeTrue();
    }

    [Fact]
    public void Dispose_releases_so_a_new_instance_can_acquire()
    {
        var name = UniqueName();
        var first = SingleInstanceGuard.TryAcquire(name);
        first.Acquired.Should().BeTrue();
        first.Dispose();

        using var again = SingleInstanceGuard.TryAcquire(name);
        again.Acquired.Should().BeTrue();
    }

    [Fact]
    public void Dispose_is_idempotent()
    {
        var g = SingleInstanceGuard.TryAcquire(UniqueName());
        g.Dispose();
        var act = () => g.Dispose();
        act.Should().NotThrow();
    }

    [Fact]
    public void Failed_acquire_does_not_release_the_holders_lock_on_dispose()
    {
        var name = UniqueName();
        using var first = SingleInstanceGuard.TryAcquire(name);
        var second = SingleInstanceGuard.TryAcquire(name);
        second.Acquired.Should().BeFalse();
        second.Dispose();

        using var third = SingleInstanceGuard.TryAcquire(name);
        third.Acquired.Should().BeFalse("the first instance still holds the lock");
    }

    [Fact]
    public void Abandoned_mutex_from_a_dead_owner_is_treated_as_acquired()
    {
        var name = UniqueName();
        // A thread takes the mutex and exits without releasing it -> abandoned.
        var t = new Thread(() =>
        {
            var m = new Mutex(false, name);
            m.WaitOne();
            GC.KeepAlive(m);
        });
        t.Start();
        t.Join();

        using var g = SingleInstanceGuard.TryAcquire(name);
        g.Acquired.Should().BeTrue();
    }

    [Theory]
    [InlineData("paper", @"Global\ThatsMyQuant.Bot.paper")]
    [InlineData("PAPER", @"Global\ThatsMyQuant.Bot.paper")]
    [InlineData("live", @"Global\ThatsMyQuant.Bot.live")]
    [InlineData(null, @"Global\ThatsMyQuant.Bot.live")]
    [InlineData("  ", @"Global\ThatsMyQuant.Bot.live")]
    [InlineData(@"pa\per/x", @"Global\ThatsMyQuant.Bot.pa_per_x")]
    public void BuildName_is_derived_from_mode_and_sanitised(string? mode, string expected)
        => SingleInstanceGuard.BuildName(mode).Should().Be(expected);

    [Fact]
    public void Exit_code_is_documented_value_distinct_from_config_error()
    {
        SingleInstanceGuard.ExitCodeAlreadyRunning.Should().Be(79);
        SingleInstanceGuard.ExitCodeAlreadyRunning.Should().NotBe(78);
    }
}
