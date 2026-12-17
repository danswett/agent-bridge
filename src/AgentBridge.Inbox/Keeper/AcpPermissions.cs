using System.Diagnostics;

namespace AgentBridge.Inbox.Keeper;

// L2 of headless launch (inbox-contract §6, r-t): the launch form's Permissions choice made explicit on the keeper's Copilot ACP child, as
// Launchers does for a console launch. "allowAll" adds --allow-all (tools, paths and URLs). "ask" adds no allow flag and takes
// COPILOT_ALLOW_ALL out of the child's environment, which would otherwise approve every tool with no permission request, so a real
// request reaches the adapter. Anything else is refused: no unknown word becomes a permission. INERT until r-t, like AcpRuntime.
// Not covered here: approvals a person saved in the CLI's own permissions config (permissions-config.json under COPILOT_HOME); whether
// they apply over ACP is qualified with the adapter (MESSAGING, slice g).
public static class AcpPermissions
{
    public const string Ask = "ask", AllowAll = "allowAll";
    public const string AllowAllVariable = "COPILOT_ALLOW_ALL", AssistedApprovalVariable = "COPILOT_ASSISTED_APPROVAL";
    static readonly string[] Granting = ["--allow", "--add-dir", "--yolo", "--assisted-approval"];

    public static ProcessStartInfo Apply(ProcessStartInfo info, string permissions)
    {
        if (permissions is not (Ask or AllowAll)) { throw new ArgumentException("acp:unknown-permissions", nameof(permissions)); }
        // Whatever built the arguments, the choice is this call's alone; a raw argument string is not checked, so it is refused.
        if (!string.IsNullOrEmpty(info.Arguments)) { throw new ArgumentException("acp:raw-arguments", nameof(info)); }
        // Any --allow… grant (tools, paths, URLs, all), an added directory, --yolo, or an approval judge decides without the person, so
        // none may be preset.
        if (info.ArgumentList.Any(a => Granting.Any(g => a.StartsWith(g, StringComparison.Ordinal))))
        { throw new ArgumentException("acp:permission-flag-preset", nameof(info)); }
        info.Environment.Remove(AllowAllVariable);
        info.Environment.Remove(AssistedApprovalVariable);
        if (permissions == AllowAll) { info.ArgumentList.Add("--allow-all"); }
        return info;
    }
}