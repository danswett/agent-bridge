namespace AgentBridge.Local;

// U8b of #6640 (no-restart-update-architecture.md section 4): the oldest app release this build's host still serves over
// the local pipe. Raise it in the release whose pipe change drops older apps; a host switch is then held while an older
// app runs (AdmissionGates.AppsServed). Read from a staged slot's copy of this assembly's metadata, never by loading it,
// so it stays a const string. "0.1.0" serves every release.
public static class PipeCompatibility
{
    public const string OldestApp = "0.1.0";
}
