using Xunit;

namespace AgentBridge.App.Tests;

public sealed class NativeInputSetupTests
{
    [Fact]
    public async Task Focus_restoration_holds_bring_into_view_below_the_scroller_only()
    {
        var root = new BringIntoViewNode(null);
        var scroller = new BringIntoViewNode(root, isScroller: true);
        var focused = new BringIntoViewNode(scroller);
        var restored = await NativeInputSetup.RestoreFocus(focused,
            (element, hold) => element.Held = hold,
            async () =>
            {
                await Task.Yield();
                Assert.False(root.Request());
                Assert.True(focused.Request());
                return true;
            });
        Assert.True(restored);
        Assert.Equal(0, scroller.Scrolls);
        Assert.False(focused.Held);
        Assert.False(focused.Request());
        Assert.Equal(1, scroller.Scrolls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Focus_restoration_releases_its_handler_after_refusal_or_failure(bool throws)
    {
        var focused = new BringIntoViewNode(null);
        var error = await Record.ExceptionAsync(async () =>
        {
            Assert.False(await NativeInputSetup.RestoreFocus(focused,
                (element, hold) => element.Held = hold,
                async () =>
                {
                    await Task.Yield();
                    Assert.True(focused.Held);
                    if (throws) { throw new InvalidOperationException("focus failed"); }
                    return false;
                }));
        });
        Assert.False(focused.Held);
        if (throws) { Assert.IsType<InvalidOperationException>(error); }
        else { Assert.Null(error); }
    }

    [Theory]
    [InlineData("SendInput")]
    [InlineData("PostMessage")]
    public void Key_press_diagnostics_keep_the_target_sampled_before_the_press(string method)
    {
        var before = new object();
        var after = new object();
        var target = before;
        var sent = NativeInputSetup.PressWithTarget(() => target, () =>
        {
            target = after;
            return method;
        });
        Assert.Same(before, sent.Target);
        Assert.Same(after, target);
        Assert.Equal(method, sent.Method);
    }

    sealed class BringIntoViewNode(BringIntoViewNode? parent, bool isScroller = false)
    {
        public bool Held { get; set; }
        public int Scrolls { get; private set; }

        public bool Request()
        {
            if (Held) { return true; }
            if (isScroller) { Scrolls++; }
            return parent?.Request() ?? false;
        }
    }

    [Theory]
    [InlineData(true, false, "2026-11-20T07:59:59Z", true)]
    [InlineData(true, true, "2026-11-20T07:59:59Z", false)]
    [InlineData(false, false, "2026-11-20T07:59:59Z", false)]
    [InlineData(true, false, "2026-11-20T08:00:00Z", false)]
    [InlineData(true, false, "2026-11-20T08:00:01Z", false)]
    public void Older_drawing_is_inconclusive_only_for_hosted_arm64_foreground_loss_before_expiry(
        bool hostedArm64, bool foregroundMatches, string now, bool inconclusive) =>
        Assert.Equal(inconclusive, NativeInputSetup.CanQuarantineHistoryForeground(
            hostedArm64, foregroundMatches, DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    // Each sample is "<ms>:<shape S><history drawn D><content in view V><r rendered frame, e scroll event><q in the quiet>".
    static (NativeInputSetup.BlankRun Run, string? Why) Burst(string samples)
    {
        var run = new NativeInputSetup.BlankRun();
        string? why = null;
        foreach (var sample in samples.Split(','))
        {
            var (ms, s) = (long.Parse(sample.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture), sample.Split(':')[1]);
            why ??= run.Observe(shape: s[0] == 'S', drawnHistory: s[1] == 'D', inView: s[2] == 'V', scrolling: !s.EndsWith('q'), rendered: s[3] == 'r', ms);
        }
        return (run, why);
    }

    // #4301: the Dec 18 release train's Arm64 trace had one rendered frame with rows realised and none in view; it failed four checks.
    [Theory]
    [InlineData("0:SDVr,16:SD-r,33:SDVr", 1, 0, 0, 1, 1)]                    // that frame: measured, 0 ms known blank
    [InlineData("0:SDVr,16:SD-r,400:SDVr", 1, 0, 0, 1, 1)]                   // and a hitch before the next frame is not the view's
    [InlineData("0:S--r,8:S--e,16:S--r,33:S--r,100:S--r,116:SDVr", 4, 100, 100, 5, 1)] // exactly the bound: within it
    [InlineData("0:S--r,50:SDVr,60:S--r,70:S--e,90:S--r,95:SDVe,99:S--r", 2, 30, 30, 5, 3)] // a drawn sample ends a run; the worst is kept
    [InlineData("0:S--r,90:S--r,95:SDVr,100:S--r,180:S--r,185:SDVr,190:S--r,270:S--r", 2, 90, 250, 6, 3)] // exactly the total bound: within it
    [InlineData("0:SDVr,16:SDVr", 0, 0, 0, 0, 0)]
    public void A_blank_view_while_scrolling_is_measured_and_within_both_bounds_fails_nothing(string samples, int frames, long ms, long total, int blank, int runs)
    {
        var (run, why) = Burst(samples);

        Assert.Null(why);
        Assert.False(run.Exceeded || run.TotalExceeded);
        Assert.Equal((frames, ms, total, blank, runs), (run.WorstFrames, run.WorstMs, run.TotalMs, run.Samples, run.Runs));
        Assert.Equal($"worst blank run {frames} rendered frames over {ms} ms, bound 100 ms; {total} ms blank in {runs} runs, bound 250 ms; {blank} blank samples", run.ToString());
    }

    // #8382's review: every run under the single-run bound, and the view flickering blank all the same.
    [Theory]
    [InlineData("0:S--r,90:S--r,95:SDVr,100:S--r,180:S--r,185:SDVr,190:S--r,270:S--r,275:SDVr,280:S--r,281:S--r")] // 90+80+80+1 ms
    [InlineData("0:S--r,90:S--e,95:SDVe,100:S--r,190:S--e,195:SDVe,200:S--r,290:S--e")]                             // three runs of 90 ms
    public void Many_short_blank_runs_that_add_up_past_the_total_bound_fail_though_none_is_over_its_own(string samples)
    {
        var (run, why) = Burst(samples);

        Assert.Equal("blank runs over the total bound", why);
        Assert.False(run.Exceeded);
        Assert.Equal(TimeSpan.FromMilliseconds(250), NativeInputSetup.BlankRun.TotalBound);
    }

    [Theory]
    [InlineData("0:S--r,16:S--r,101:S--r,116:SDVr", "a blank run over the bound")]  // 101 ms known blank
    [InlineData("0:S--r,50:S--r,101:SDVr,200:S--r,301:S--e", "a blank run over the bound")] // a later run, ended by a scroll event's sample
    [InlineData("0:SDVr,16:SD-rq", "blank in the quiet")]                             // nothing is moving: one blank frame is a flash
    [InlineData("0:S--r,16:S--rq", "blank in the quiet")]                             // a run carried into the quiet
    [InlineData("0:SDVr,16:-DVr", "broken shape")]                                    // the extent shrank or rows went missing
    [InlineData("0:---r", "broken shape")]
    [InlineData("0:S-Vr", "no drawn history")]                                        // something in view but no history: not blank
    public void A_blank_run_over_the_bound_or_any_other_invalid_sample_fails_and_says_why(string samples, string why) =>
        Assert.Equal(why, Burst(samples).Why);

    [Fact]
    public void The_bound_is_a_tenth_of_a_second_and_a_run_once_over_it_stays_failed()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(100), NativeInputSetup.BlankRun.Bound);
        var run = new NativeInputSetup.BlankRun();
        run.Observe(true, true, false, true, true, 0);
        Assert.Equal("a blank run over the bound", run.Observe(true, true, false, true, true, 150));
        Assert.Equal("a blank run over the bound", run.Observe(true, true, true, true, true, 166));
    }

    [Fact]
    public void A_background_window_fails_before_any_later_input()
    {
        var attempts = 0;
        var posted = false;
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            NativeInputSetup.RequireForeground(() => { attempts++; return false; },
                () => NativeInputSetup.Foreground("CoreWindow", "Microsoft account", "WWAHost"));
            posted = true;
        });
        Assert.Equal(2, attempts);
        Assert.False(posted);
        Assert.Equal("setup: window not foreground (class: \"CoreWindow\"; title: \"Microsoft account\"; process: \"WWAHost\")", error.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Acquiring_foreground_on_either_attempt_allows_the_case(int successOn)
    {
        var attempts = 0;
        NativeInputSetup.RequireForeground(() => ++attempts == successOn,
            () => throw new InvalidOperationException("Owner lookup must not run after success."));
        Assert.Equal(successOn, attempts);
    }

    [Fact]
    public void Foreground_diagnostics_keep_owner_fields_on_one_line() =>
        Assert.Equal("class: \"unknown\"; title: \"Microsoft\\r\\naccount\"; process: \"unknown\"",
            NativeInputSetup.Foreground(null, "Microsoft\r\naccount", ""));

    [Theory]
    [InlineData(10, 20, 10, 10, 7, 42, 7, 42, true)]
    [InlineData(0, 20, 10, 10, 7, 42, 7, 42, false)]
    [InlineData(10, 0, 10, 10, 7, 42, 7, 42, false)]
    [InlineData(10, 10, 10, 10, 7, 42, 7, 42, false)]
    [InlineData(10, 20, 30, 10, 7, 42, 7, 42, false)]
    [InlineData(10, 20, 10, 30, 7, 42, 7, 42, false)]
    [InlineData(10, 20, 10, 10, 0, 42, 0, 42, false)]
    [InlineData(10, 20, 10, 10, 7, 42, 8, 42, false)]
    [InlineData(10, 20, 10, 10, 7, 0, 7, 0, false)]
    [InlineData(10, 20, 10, 10, 7, 42, 7, 43, false)]
    public void Posted_input_requires_a_focused_child_of_the_foreground_app_on_its_thread_and_process(
        int window, int focus, int root, int foreground, uint thread, uint process, uint windowThread, uint windowProcess, bool ready) =>
        Assert.Equal(ready, NativeInputSetup.TargetReady(window, focus, root, foreground, thread, process, windowThread, windowProcess));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Acquisition_activates_and_releases_before_verifying_ownership(bool attached)
    {
        var calls = new List<string>();
        var owned = false;
        var acquired = NativeInputSetup.AcquireForeground(
            () => { calls.Add("verify"); return owned; },
            () => { calls.Add("attach"); return attached; },
            () => { calls.Add("activate"); owned = true; },
            value => { Assert.Equal(attached, value); calls.Add("release"); });
        Assert.True(acquired);
        Assert.Equal(new[] { "verify", "attach", "activate", "release", "verify" }, calls);
    }

    [Fact]
    public void An_owned_window_needs_no_attachment_or_activation()
    {
        Assert.True(NativeInputSetup.AcquireForeground(() => true,
            () => throw new InvalidOperationException("No attach expected."),
            () => throw new InvalidOperationException("No activation expected."),
            _ => throw new InvalidOperationException("No release expected.")));
    }

    [Fact]
    public void Activation_failure_still_releases_the_attached_input_queue()
    {
        var released = false;
        var error = Assert.Throws<InvalidOperationException>(() =>
            NativeInputSetup.AcquireForeground(() => false, () => true,
                () => throw new InvalidOperationException("activation failed"),
                attached => { Assert.True(attached); released = true; }));
        Assert.True(released);
        Assert.Equal("activation failed", error.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Terminal_fallback_runs_once_between_attempts_and_never_allows_unowned_input(int successOn)
    {
        var calls = new List<string>();
        var attempts = 0;
        var owned = false;
        var posted = false;
        var error = Record.Exception(() =>
        {
            NativeInputSetup.RequireForeground(() => NativeInputSetup.AcquireForeground(
                () => owned, () => { calls.Add("attach"); return true; },
                () => { calls.Add("activate"); owned = ++attempts == successOn; },
                _ => calls.Add("release")),
                () => NativeInputSetup.Foreground("CASCADIA_HOSTING_WINDOW_CLASS", @"C:\Windows\system32\wsl.exe", "WindowsTerminal"),
                () => calls.Add("minimize"));
            posted = true;
        });
        Assert.Equal(Math.Min(successOn, 2), attempts);
        Assert.Equal(successOn <= 2, posted);
        Assert.Equal(successOn == 1
            ? new[] { "attach", "activate", "release" }
            : new[] { "attach", "activate", "release", "minimize", "attach", "activate", "release" }, calls);
        if (successOn <= 2) { Assert.Null(error); }
        else
        {
            var failure = Assert.IsType<InvalidOperationException>(error);
            Assert.Equal("setup: window not foreground (class: \"CASCADIA_HOSTING_WINDOW_CLASS\"; title: \"C:\\\\Windows\\\\system32\\\\wsl.exe\"; process: \"WindowsTerminal\")", failure.Message);
        }
    }

    [Fact]
    public void Release_failure_blocks_input_without_retrying()
    {
        var attempts = 0;
        var posted = false;
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            NativeInputSetup.RequireForeground(() => NativeInputSetup.AcquireForeground(
                () => false, () => true, () => attempts++,
                _ => throw new InvalidOperationException("release failed")), () => "unused",
                () => throw new InvalidOperationException("No retry expected."));
            posted = true;
        });
        Assert.False(posted);
        Assert.Equal(1, attempts);
        Assert.Equal("release failed", error.Message);
    }

    [Theory]
    [InlineData(true, "CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", true)]
    [InlineData(true, "CASCADIA_HOSTING_WINDOW_CLASS", "windowsterminal", true)]
    [InlineData(false, "CASCADIA_HOSTING_WINDOW_CLASS", "WindowsTerminal", false)]
    [InlineData(true, "OtherWindow", "WindowsTerminal", false)]
    [InlineData(true, "CASCADIA_HOSTING_WINDOW_CLASS", "OtherProcess", false)]
    [InlineData(true, null, null, false)]
    public void Only_the_hosted_arm64_terminal_owner_can_be_minimized(bool hostedArm64, string? windowClass, string? process, bool allowed) =>
        Assert.Equal(allowed, NativeInputSetup.CanMinimizeTerminal(hostedArm64, windowClass, process));
}
