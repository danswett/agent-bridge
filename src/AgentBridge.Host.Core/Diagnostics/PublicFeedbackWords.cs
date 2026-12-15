namespace AgentBridge.Host.Core.Diagnostics;

// #7456: the only words public feedback text may use, lower-case (PublicFeedbackCheck). Prose is plain English for a symptom, an area,
// a fixed code or a generic repro step; Code is the parts of our own type and method names, for frames and exception types. A word not
// here blocks the text (unknown-word): an alias, a secret or anything encoded is never on it. Adding a word is a reviewed change.
static class PublicFeedbackWords
{
    public static readonly HashSet<string> Prose = new(("a about above after again all already also an and any app apply applied are area arm64 as at attach attached " +
        "away back bad banner before being below between blank both bridge broken bug build button by can cancel cancelled cannot card change changed " +
        "chat check checked choose chosen clean click clicked close closed closes code codex command complete completed connect connected connecting " +
        "connection copilot copy count crash crashed crashes crashing current data default delay delayed delete deleted device dialog did disconnect " +
        "disconnected do does done double download downloaded downloading drop dropped during each empty enter error errors every exception exit exited " +
        "exits expected fail failed fails failing failure feedback field file first fix fixed for freeze freezes frozen from full gap get go goes gone " +
        "hang hangs hanging has have hidden hide high history home host hour hours if in install installed installing instead into is it its join keep " +
        "key kept last late later launch launched launches leave left less let lines list load loaded loading local log login long loop lost low machine " +
        "machines many may memory menu message messages minute minutes missing mode more move moved never new next no none not nothing notification " +
        "now of off old on once one only open opened opens or order other out over page paste pause paused permission phone pick pipe plan press " +
        "pressed previous prompt question questions quit read ready reason receive received reconnect reconnects refresh relay release reload " +
        "remove removed rename reopen repeat repeated reply report reports repro request resize restart restarted restarts resume retry return " +
        "returns roster run running runs same save saved screen scroll second seconds see select selected send sending sends sent server session " +
        "sessions set setting settings shown shows sign signed signs slow some start started starting starts state status step still stop " +
        "stopped stops stuck switch switched symptom tab tap text than that the then there this time times to too tray try turn turned turns " +
        "twice two type typed unable under undo unexpected update updated updates updating upload uploaded use used user wait waited waiting " +
        "waits was watch went were when which while white window windows with without work works wrong x64 yet").Split(' '));

    public static readonly HashSet<string> Code = new(("abort access account act action adapter add agent alias answer answers api arguments async " +
        "auto base begin bind binding bundle cache call caller channel claim client collect commit committer complete compose config confirm consent " +
        "context control controller converter coordinator core create decide decode delivery depart departure detail diagnostics discovery dispatch " +
        "dispose encode entry envelope evaluate event events factory feed fence find flush gate guard handle handler handoff health heal hello hook " +
        "hooks identity inbox info init intake intent invoke item journal ledger lease lifecycle link listen manage manager map marker model monitor " +
        "observer offer outbox parse peer peers policy post process processor protocol provider publish push queue reader reattach reconcile " +
        "recovery register registry renew resolve response result router rule runner schedule secure seal sender service settle shell skew slot " +
        "slots snapshot source spawn stage store stream subscribe supervisor task tick timer token transaction transport trigger uplink usage " +
        "validate value version view watcher worker writer updater system microsoft invalid operation argument null timeout io unauthorized supported implemented object disposed format index range found http json canceled aggregate socket overflow").Split(' '));
}
