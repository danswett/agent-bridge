using AgentBridge.Quality;
using Xunit;

// #4490 P2-3 (review of #4479). The guard runs on the plan job's critical path of every pull request, so it is bounded: it checks only what the history it was given can answer (a line last changed
// before a shallow boundary is "not checked", never blamed on the boundary commit), and it stops at a hard time box and line budget and says what it did not check.
public sealed class SilentRevertLimitsTests : GitRepoTestBase
{
    // A shallow clone: the only commit it has is the boundary, so every line "last changed" there is only known to be older. Blaming it on the boundary commit would name the wrong pull request.
    [Fact]
    public void Lines_last_changed_before_the_fetched_history_are_noted_not_blamed_on_the_boundary_commit()
    {
        Commit("Add the lite delivery (#1)", ("src/Lite.cs", Lines("old", 4)));
        Commit("Touch something else (#2)", ("src/Other.cs", "x\n"));
        var shallow = Path.Combine(Path.GetTempPath(), $"revert-shallow-{Guid.NewGuid():N}");
        try
        {
            ChangedFiles.Git(Path.GetTempPath(), "clone", "-q", "--depth", "1", "--no-local", new Uri(Repo).AbsoluteUri, shallow);
            ChangedFiles.Git(shallow, "switch", "-q", "-c", "feature");
            ChangedFiles.Git(shallow, "config", "blame.showRoot", "true");                          // a local setting that would make the shallow boundary look like a real root
            File.WriteAllText(Path.Combine(shallow, "src", "Lite.cs"), Lines("old", 1));
            ChangedFiles.Git(shallow, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-am", "Remove lines");

            var report = SilentRevert.Check(shallow, "origin/main", "HEAD", ownPr: null);

            Assert.Empty(report.Removals);                                                      // not "#2": the boundary commit is not where those lines were last changed
            Assert.Contains(report.Notes, n => n.Contains("3 deleted lines", StringComparison.Ordinal) && n.Contains("before the fetched history", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(shallow, "*", SearchOption.AllDirectories)) { File.SetAttributes(file, FileAttributes.Normal); }
            Directory.Delete(shallow, true);
        }
    }

    // Each of these used to throw (no report, an error annotation); the guard only warns, so each is a note and exit 0.
    [Fact]
    public void Thousands_of_deleted_lines_in_one_file_are_blamed_in_pieces_not_in_one_command_line_too_long_for_Windows()
    {
        Commit("Add a big file (#7)", ("src/Big.cs", Lines("row", 4000)));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete it", ("src/Big.cs", ""));
        var output = new StringWriter();

        Assert.Equal(0, Program.Run(["silent-revert", "--repo", Repo, "--base", "main"], output));
        Assert.Contains("this PR removes lines from #7: 4000 lines", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_summary_file_that_cannot_be_written_is_a_note_and_the_report_still_exits_0()
    {
        Commit("Add (#7)", ("a.cs", Lines("a", 3)));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("a.cs", ""));
        var output = new StringWriter();

        Assert.Equal(0, Program.Run(["silent-revert", "--repo", Repo, "--base", "main", "--summary", Repo], output));        // a directory, not a file
        Assert.Contains("this PR removes lines from #7", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("job summary could not be written", output.ToString(), StringComparison.Ordinal);
    }

    // The guard must never say "no lines removed" about a change it could not read, and every way it can fail is a note and exit 0.
    [Fact]
    public void A_change_it_cannot_read_is_a_note_never_no_lines_removed()
    {
        Commit("Add (#7)", (".gitattributes", "*.txt -diff\n"), ("b.txt", Lines("b", 3)), ("c.cs", Lines("c", 3)), ("a.bin", "x\0y\n"));
        Git("switch", "-q", "-c", "feature");
        Git("config", "diff.noprefix", "true"); Git("config", "diff.external", "false");                                            // a prefix and a diff tool of the machine's own
        Commit("Delete", ("a.bin", ""), ("b.txt", ""), ("c.cs", ""));

        var report = SilentRevert.Check(Repo, "main", "HEAD", ownPr: null);

        Assert.Equal(3, Assert.Single(report.Removals).Lines);                                                                      // c.cs, read through the machine's config
        Assert.Contains(report.Notes, n => n.StartsWith("2 changes could not be read", StringComparison.Ordinal));                // the binary file and the -diff one
        var quoted = new List<string>();
        Assert.Empty(SilentRevert.DeletedLines("--- \"a/x\\\"y\"\n+++ /dev/null\n@@ -1 +0,0 @@\n-gone\n", quoted));            // a path git quotes
        Assert.Single(quoted);
    }

    [Fact]
    public void Every_way_to_fail_is_a_note_and_exit_0_without_a_path()
    {
        Commit("Add (#7)", ("a.cs", Lines("a", 3)), ("b.cs", Lines("b", 3)));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("a.cs", ""), ("b.cs", ""));
        string[][] runs = [["--repo", Repo], ["--repo", Repo, "--base", "main", "--pr", "99999999999"], ["--repo", Repo, "--base", "main", "--max-seconds", "99999999999"], ["--repo", Repo, "--base", "main", "--summary", ""], ["--repo", Repo, "--base", "main", "--pr", ""], ["--repo", Repo, "--base", "main", "--summary", Repo]];
        foreach (var run in runs)
        {
            var output = new StringWriter();
            Assert.Equal(0, Program.Run(["silent-revert", .. run], output));
            Assert.DoesNotContain(Repo, output.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        Git("config", "blame.ignoreRevsFile", "missing-file");                                                                      // git blame itself fails
        var failed = SilentRevert.Check(Repo, "main", "HEAD", ownPr: null);
        Assert.Empty(failed.Removals);
        Assert.Equal(2, failed.Notes.Count(n => n.StartsWith("git could not blame", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_command_reads_pr_and_max_seconds_and_a_stopped_check_still_exits_0()
    {
        Commit("Add (#7)", ("a.cs", Lines("a", 3)));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("a.cs", ""));
        string Out(params string[] more) { var o = new StringWriter(); Assert.Equal(0, Program.Run(["silent-revert", "--repo", Repo, "--base", "main", .. more], o)); return o.ToString(); }

        Assert.Contains("lines from #7", Out(), StringComparison.Ordinal);
        Assert.DoesNotContain("lines from #7", Out("--pr", "7"), StringComparison.Ordinal);                                        // the own PR is left out (and "pr" takes a value)
        Assert.Contains("0 s time box", Out("--max-seconds", "0"), StringComparison.Ordinal);
        Assert.DoesNotContain("lines from #7", Out("--head", "main"), StringComparison.Ordinal);                                    // --head is read: main against main deletes nothing
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void A_nonpositive_own_pull_request_number_is_a_visible_refusal_not_a_clean_report(string pr)
    {
        Commit("Add without a pull request", ("a.cs", "old\n"));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("a.cs", ""));
        var output = new StringWriter();

        Assert.Equal(0, Program.Run(["silent-revert", "--repo", Repo, "--base", "main", "--pr", pr], output));

        Assert.Contains("pull request number must be positive", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("nothing was checked", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("No lines removed", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_valid_own_pull_request_number_does_not_hide_unattributed_deletions()
    {
        Commit("Add without a pull request", ("a.cs", "old\n"));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("a.cs", ""));
        var output = new StringWriter();

        Assert.Equal(0, Program.Run(["silent-revert", "--repo", Repo, "--base", "main", "--pr", "7"], output));

        Assert.Contains("this PR removes lines from a commit with no PR number", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("not checked:", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_renamed_file_is_deleted_lines_and_a_re_indented_test_is_not_a_deleted_test()
    {
        Commit("Add (#7)", ("src/Old File.cs", Lines("o", 3)), ("tests/ATests.cs", "class A {\n  [Fact]\n  public void Kept() { }\n}\n"));
        Git("switch", "-q", "-c", "feature");
        Git("mv", "src/Old File.cs", "src/New.cs"); Git("mv", "tests/ATests.cs", "tests/BTests.cs");
        Commit("Rename the file, move and re-indent the test", ("tests/BTests.cs", "class A {\n    [Fact]\n    public void Kept() { }\n}\n"));

        var removal = Assert.Single(SilentRevert.Check(Repo, "main", "HEAD", ownPr: null).Removals);

        Assert.Equal(7, removal.Lines);                                                                                             // the 3 renamed lines (a path with a space) and the 4 lines of the moved, re-indented test file (it is not named as deleted tests)
        Assert.Empty(removal.Tests);
    }

    // A deleted test is named unless a test METHOD of that name is still declared in a test file: a mention in a doc does not keep it, a same-named method in another class does (and is said so in the README).
    [Fact]
    public void A_deleted_test_is_named_unless_a_method_of_that_name_is_still_declared_in_a_test_file()
    {
        Commit("Add (#7)", ("tests/ATests.cs", "class A {\n  [Fact]\n  public void Gone_one() { }\n  [Fact]\n  public void Also_in_b() { }\n}\n"), ("docs/parity.md", "cites Gone_one\n"));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("tests/ATests.cs", "class A {\n}\n"), ("tests/BTests.cs", "class B {\n  [Fact]\n  public void Also_in_b() { }\n}\n"));

        Assert.Equal(["Gone_one"], Assert.Single(SilentRevert.Check(Repo, "main", "HEAD", ownPr: null).Removals).Tests.Select(t => t.Name));
    }

    // Naming the deleted tests is inside the time box too: with the box spent it is one note, not one git call per test.
    [Fact]
    public void With_the_time_box_spent_deleted_tests_are_not_searched_for_and_the_note_says_so()
    {
        Commit("Add (#7)", ("tests/ATests.cs", "class A {\n  [Fact]\n  public void One() { }\n  [Fact]\n  public void Two() { }\n}\n"));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("tests/ATests.cs", ""));

        Assert.Contains(SilentRevert.Check(Repo, "main", "HEAD", ownPr: null, new SilentRevert.Limits(MaxSeconds: 0)).Notes, n => n.StartsWith("2 deleted tests were not named", StringComparison.Ordinal));
    }

    // blame applies a textconv driver by default: one that adds lines would move every line and name the wrong pull request.
    [Fact]
    public void A_textconv_driver_does_not_change_which_pull_request_is_named()
    {
        Commit("Add (#1)", (".gitattributes", "*.cs diff=up\n"), ("f.cs", Lines("f", 3)));
        Commit("Change the first line (#2)", ("f.cs", "changed\n" + Lines("f", 3)[Lines("f", 1).Length..]));
        Git("config", "diff.up.textconv", "sh -c 'printf \"x\\nx\\nx\\n\"; cat \"$1\"' sh");
        Git("switch", "-q", "-c", "feature");
        Commit("Delete", ("f.cs", ""));

        Assert.Contains(SilentRevert.Check(Repo, "main", "HEAD", ownPr: null).Removals, r => r.Pr == 2);
    }

    [Fact]
    public void The_workflow_step_is_a_warning_only_and_bounded_and_the_catalog_lists_the_guard()
    {
        var root = ChangedFiles.RepoRoot(AppContext.BaseDirectory);
        var step = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")).Replace("\r\n", "\n", StringComparison.Ordinal).Split("- name: Silent-revert guard")[1].Split("\n      - name:")[0];

        foreach (var needle in new[] { "if: github.event_name == 'pull_request'", "continue-on-error: true", "timeout-minutes: 5", "timeout 60 git fetch --no-tags --depth=1000", "|| echo \"::notice", "--max-seconds 90 --max-lines 20000" })
            Assert.Contains(needle, step, StringComparison.Ordinal);
        Assert.DoesNotContain("${{", step.Split("run: |")[1], StringComparison.Ordinal);
        Assert.Contains(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")).Suites, s => s.Id == "silent-revert-guard");
    }

    [Fact]
    public void The_line_budget_and_the_time_box_stop_the_check_and_say_how_much_was_not_checked()
    {
        Commit("Add three files (#7)", ("a.cs", Lines("a", 10)), ("b.cs", Lines("b", 10)), ("c.cs", Lines("c", 10)));
        Git("switch", "-q", "-c", "feature");
        Commit("Delete them", ("a.cs", ""), ("b.cs", ""), ("c.cs", ""));

        var output = new StringWriter();
        var exit = Program.Run(["silent-revert", "--repo", Repo, "--base", "main", "--max-lines", "15", "--max-seconds", "90"], output);       // the command takes both limits
        var spent = SilentRevert.Check(Repo, "main", "HEAD", ownPr: null, new SilentRevert.Limits(MaxSeconds: 0, MaxLines: 20000));

        Assert.Equal(0, exit);
        Assert.Contains("this PR removes lines from #7: 15 lines", output.ToString(), StringComparison.Ordinal);   // checked up to the budget, no further
        Assert.Contains("15 of 30 deleted lines; the rest are not checked", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("line budget", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("- not checked: stopped", output.ToString(), StringComparison.Ordinal);                                      // the job summary keeps only these lines
        Assert.Empty(spent.Removals);                                                                                                                   // the time box was already spent before the first file
        var missing = new StringWriter();
        Assert.Equal(0, Program.Run(["silent-revert", "--repo", Repo, "--base", "origin/no-such-branch"], missing));        // a base this clone lacks: a note, not an error
        Assert.Contains("nothing was checked", missing.ToString(), StringComparison.Ordinal);
        Assert.Contains("Could not check everything", missing.ToString(), StringComparison.Ordinal);                                                    // not "No lines removed"
        Assert.Contains(spent.Notes, n => n.Contains("time box", StringComparison.Ordinal) && n.Contains("0 of 30", StringComparison.Ordinal));
    }
}
