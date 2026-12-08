using AgentBridge.App.Core;
using AgentBridge.Roster;
using Xunit;

// The approving side of device approval (#55 section 4): the person types code 1, and nothing is signed without a presence proof.
public sealed class ApproveViewModelTests
{
    sealed class Spy(string kind) : IPresenceProof
    {
        public int Signs;
        public string Kind => kind;
        public bool TrySign(byte[] message, out byte[] signature) { Signs++; signature = [1]; return true; }
    }

    sealed class Setup
    {
        public readonly ExchangePair Pair;
        public readonly Spy Proof;
        public readonly ApproveViewModel Approve;
        public readonly List<ApprovalRequest> Signed = [];
        public bool SignResult = true;
        public Action? OnSign;

        public Setup(string presence = Presence.Key, ExchangePair? pair = null, string id = "3f9a2c71b0de4a5f0123456789abcdef", string name = "Kitchen laptop")
        {
            Pair = pair ?? new ExchangePair();
            Proof = new Spy(presence);
            Approve = new ApproveViewModel(Pair.Approver, new PendingDevice(name, "app", "windows", id, Pair.Time.Now.AddMinutes(-2)), Proof,
                r => { Signed.Add(r); OnSign?.Invoke(); return SignResult; }, Pair.Time);
            Pair.Exchange();
        }
    }

    [Fact]
    public void The_approvers_code_2_stays_hidden_until_the_person_has_typed_code_1_right()
    {
        var s = new Setup();
        Assert.Null(s.Approve.Code2);

        Assert.Equal(CodeResult.Wrong, s.Approve.EnterCode1(s.Pair.WrongCode));
        Assert.Null(s.Approve.Code2);
        Assert.Equal((ApproveState.WaitingForCode1, EnrollmentTexts.Wrong), (s.Approve.State, s.Approve.StatusText));

        Assert.Equal(CodeResult.Match, s.Approve.EnterCode1(s.Pair.Join.Code1));
        Assert.Matches(@"^\d{3} \d{3}$", s.Approve.Code2);
        Assert.Equal(ApproveState.Code2Shown, s.Approve.State);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("abcdef")]
    [InlineData("12 34 5\n")]
    public void Anything_but_six_digits_is_not_a_match_and_shows_no_code_2(string typed)
    {
        var s = new Setup();

        Assert.Equal(CodeResult.Wrong, s.Approve.EnterCode1(typed));
        Assert.Null(s.Approve.Code2);
    }

    [Fact]
    public void Three_wrong_code_1_entries_end_that_devices_attempts_and_three_in_an_hour_lock_the_approver()
    {
        var lockA = new EnrollmentLockout(EnrollmentLockout.Counts.WrongEntries, () => new ExchangePair.Clock().Now);
        var first = new Setup(pair: new ExchangePair(lockA: lockA, pendingId: "aaaa0000aaaa0000aaaa0000aaaa0000"));
        Assert.Equal(CodeResult.Wrong, first.Approve.EnterCode1(first.Pair.WrongCode));
        Assert.Equal(CodeResult.Wrong, first.Approve.EnterCode1(first.Pair.WrongCode));
        Assert.Equal(CodeResult.Ended, first.Approve.EnterCode1(first.Pair.WrongCode));
        Assert.Equal((ApproveState.Ended, EnrollmentTexts.Ended), (first.Approve.State, first.Approve.StatusText));

        var other = new Setup(pair: new ExchangePair(lockA: lockA, pendingId: "bbbb0000bbbb0000bbbb0000bbbb0000"));
        Assert.Equal(CodeResult.Locked, other.Approve.EnterCode1(other.Pair.Join.Code1));
        Assert.Equal((ApproveState.Locked, EnrollmentTexts.Locked), (other.Approve.State, other.Approve.StatusText));
    }

    [Fact]
    public void A_name_is_one_to_sixty_four_characters_with_no_control_characters_and_a_refusal_keeps_the_old_one()
    {
        var s = new Setup();

        Assert.True(s.Approve.SetName("  Office PC  "));
        Assert.Equal("Office PC", s.Approve.Name);
        Assert.False(s.Approve.SetName("   "));
        Assert.False(s.Approve.SetName(new string('x', 65)));
        Assert.False(s.Approve.SetName("bad\u0007name"));
        Assert.Equal("Office PC", s.Approve.Name);
        Assert.True(s.Approve.SetName(new string('x', 64)));
    }

    [Fact]
    public void The_banner_names_the_device_its_kind_its_id_and_how_long_ago_it_signed_in_in_fixed_phrases()
    {
        Assert.Equal("A new device wants to join: Kitchen laptop, says it is a Windows app, id 3f9a 2c71 b0de 4a5f, signed in 2 min ago", new Setup().Approve.Banner);
        Assert.Equal("a device of an unknown kind", ApproveTexts.KindText("<script>", "x"));
    }

    [Fact]
    public void The_banner_rejects_malformed_device_ids_instead_of_showing_untrusted_or_truncated_text()
    {
        foreach (var id in new[]
        {
            "", "123", new string('a', 31), new string('a', 33), new string('A', 32),
            new string('a', 15) + "\u202E" + new string('b', 16),
            new string('a', 15) + "\uD800" + new string('b', 16),
        })
        {
            var error = Assert.Throws<ArgumentException>(() => new Setup(id: id));
            Assert.Equal("pending", error.ParamName);
        }
    }

    [Fact]
    public void With_no_presence_proof_approving_ends_in_CannotApprove_and_never_signs_or_asks_the_proof()
    {
        var s = new Setup(Presence.None);
        s.Approve.EnterCode1(s.Pair.Join.Code1);
        s.Approve.OnJoinerOk();
        Assert.False(s.Approve.CanApprove);

        Assert.Equal(ApproveResult.CannotApprove, s.Approve.Approve());

        Assert.Equal((ApproveState.CannotApprove, ApproveTexts.CannotApprove), (s.Approve.State, s.Approve.StatusText));
        Assert.Empty(s.Signed);
        Assert.Equal(0, s.Proof.Signs);
        Assert.False(new Setup("something-else").Approve.CanApprove);
    }

    [Fact]
    public void With_a_presence_proof_approving_waits_for_the_joiners_ok_then_signs_this_exchanges_transcript_and_the_edited_name()
    {
        var s = new Setup(Presence.Key);
        Assert.Equal(ApproveResult.NotReady, s.Approve.Approve());
        s.Approve.EnterCode1(s.Pair.Join.Code1);
        s.Approve.SetName("Office PC");
        Assert.Equal(ApproveResult.NotReady, s.Approve.Approve());
        Assert.Empty(s.Signed);

        s.Approve.OnJoinerOk();
        Assert.Equal(ApproveResult.Approved, s.Approve.Approve());

        var request = Assert.Single(s.Signed);
        Assert.Equal(s.Pair.Approver.TranscriptToSign, request.Transcript);
        Assert.Equal("Office PC", request.Name);
        Assert.Same(s.Proof, request.Proof);
        Assert.Equal(ApproveState.Approved, s.Approve.State);
    }

    [Fact]
    public void A_joiner_ok_before_code_1_matched_does_not_make_the_approval_ready_and_a_failed_signing_can_be_tried_again()
    {
        var s = new Setup(Presence.WebAuthn);
        s.Approve.OnJoinerOk();
        Assert.Equal(ApproveState.WaitingForCode1, s.Approve.State);

        s.Approve.EnterCode1(s.Pair.Join.Code1);
        s.Approve.OnJoinerOk();
        s.SignResult = false;
        Assert.Equal(ApproveResult.Failed, s.Approve.Approve());
        Assert.Equal((ApproveState.ReadyToApprove, EnrollmentTexts.Generic), (s.Approve.State, s.Approve.StatusText));
        s.SignResult = true;
        Assert.Equal(ApproveResult.Approved, s.Approve.Approve());
    }

    [Fact]
    public void An_invalid_initial_name_cannot_be_signed_until_the_person_supplies_a_valid_name()
    {
        foreach (var name in new[]
        {
            "bad\nname", "bad\u202Ename", "\uD800", new string('x', 65), "   ",
            "Phone\n", "\tOffice", "Office\r", "\u0085Phone", "Phone\u00A0", "\u2028Office", " \tOffice ",
        })
        {
            var s = new Setup(name: name);
            Assert.Empty(s.Approve.Name);
            Assert.Equal(EnrollmentTexts.Generic, s.Approve.StatusText);
            s.Approve.EnterCode1(s.Pair.Join.Code1);
            s.Approve.OnJoinerOk();
            Assert.Equal(ApproveResult.Failed, s.Approve.Approve());
            Assert.Empty(s.Signed);
            Assert.True(s.Approve.SetName("My phone"));
            Assert.Equal(ApproveResult.Approved, s.Approve.Approve());
            Assert.Equal("My phone", Assert.Single(s.Signed).Name);
        }
    }

    [Fact]
    public void Edited_names_reject_hidden_or_invalid_Unicode_and_count_supplementary_scalars_once()
    {
        var s = new Setup();
        foreach (var name in new[]
        {
            "bad\u202Ename", "bad\u200Bname", "\uD800", "\uDC00", "\u0301name",
            "\tOffice", "Phone\n", "Office\r", "\u0085Phone", "Phone\u00A0", "\u2028Office", " \tOffice ",
        })
        {
            Assert.False(s.Approve.SetName(name));
            Assert.Equal("Kitchen laptop", s.Approve.Name);
        }
        var name64 = string.Concat(Enumerable.Repeat("\U0001F600", 63)) + "e\u0301";
        Assert.False(s.Approve.SetName(name64));
        Assert.True(s.Approve.SetName(string.Concat(Enumerable.Repeat("\U0001F600", 64))));
        Assert.True(s.Approve.SetName("  Cafe\u0301  "));
        Assert.Equal("Cafe\u0301", s.Approve.Name);
    }

    [Fact]
    public void The_banner_reveals_untrusted_hidden_characters_and_line_breaks_instead_of_rendering_them()
    {
        var s = new Setup(name: "bad\u202E\n\t\uD800name");
        Assert.Contains(@"bad\u202E\u000A\u0009\uD800name", s.Approve.Banner);
    }

    [Theory]
    [InlineData(false, Presence.Key)]
    [InlineData(true, Presence.Key)]
    [InlineData(false, Presence.None)]
    [InlineData(true, Presence.None)]
    public void Code_2_notifies_bindings_when_it_appears_and_when_an_observed_expiry_hides_it(bool joinerOk, string presence)
    {
        var s = new Setup(presence);
        var values = new List<string?>();
        s.Approve.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ApproveViewModel.Code2)) { values.Add(s.Approve.Code2); } };
        s.Approve.EnterCode1(s.Pair.Join.Code1);
        Assert.NotNull(s.Approve.Code2);
        Assert.Equal(s.Approve.Code2, Assert.Single(values));
        if (joinerOk) { s.Approve.OnJoinerOk(); }
        s.Pair.Time.Now += TimeSpan.FromMinutes(5);
        var noPresence = presence == Presence.None;
        Assert.Equal(noPresence ? ApproveResult.CannotApprove : ApproveResult.Failed, s.Approve.Approve());
        Assert.Equal(noPresence ? (ApproveState.CannotApprove, ApproveTexts.CannotApprove) : (ApproveState.Ended, EnrollmentTexts.Ended),
            (s.Approve.State, s.Approve.StatusText));
        Assert.Equal(2, values.Count);
        Assert.Null(values[1]);
        Assert.Empty(s.Signed);
        Assert.Equal(0, s.Proof.Signs);
    }

    [Fact]
    public void No_presence_does_not_overwrite_an_ended_or_locked_attempt()
    {
        var s = new Setup(Presence.None);
        for (var i = 0; i < 3; i++) { s.Approve.EnterCode1(s.Pair.WrongCode); }
        Assert.Equal(ApproveResult.NotReady, s.Approve.Approve());
        Assert.Equal((ApproveState.Ended, EnrollmentTexts.Ended), (s.Approve.State, s.Approve.StatusText));
        var locked = new Setup(Presence.None, new ExchangePair(lockA: s.Pair.LockA));
        Assert.Equal(CodeResult.Locked, locked.Approve.EnterCode1(locked.Pair.Join.Code1));
        Assert.Equal(ApproveResult.NotReady, locked.Approve.Approve());
        Assert.Equal((ApproveState.Locked, EnrollmentTexts.Locked), (locked.Approve.State, locked.Approve.StatusText));
        Assert.Empty(s.Signed);
        Assert.Empty(locked.Signed);
    }

    [Fact]
    public void Signing_cannot_reenter_approval_and_a_thrown_callback_does_not_latch_the_guard()
    {
        var s = new Setup();
        s.Approve.EnterCode1(s.Pair.Join.Code1);
        s.Approve.OnJoinerOk();
        var nested = ApproveResult.Failed;
        s.OnSign = () => { s.OnSign = null; nested = s.Approve.Approve(); throw new InvalidOperationException("sign failed"); };
        Assert.Throws<InvalidOperationException>(() => s.Approve.Approve());
        Assert.Equal(ApproveResult.NotReady, nested);
        Assert.Single(s.Signed);
        Assert.Equal(ApproveResult.Approved, s.Approve.Approve());
        Assert.Equal(2, s.Signed.Count);
        Assert.Equal(ApproveResult.NotReady, s.Approve.Approve());
    }
}
