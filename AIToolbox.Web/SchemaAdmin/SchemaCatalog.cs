using AIToolbox.Ductwork.Core.Data;
using AIToolbox.Web.ArPayments;
using AIToolbox.Web.Docs;

namespace AIToolbox.Web.SchemaAdmin;

/// <summary>What a migration does and why the feature needs it, written for the administrator who is about to apply it.</summary>
public sealed record MigrationNote(string Summary, string Why);

/// <summary>
/// One feature's database schema: how to build its migration runner, and a plain-language note for every migration.
/// A test requires a note for each embedded script, so a new migration cannot be added without explaining it here.
/// </summary>
public sealed record SchemaDefinition(
    string Key,
    string Title,
    string Purpose,
    string SchemaName,
    Func<MigrationRunner> CreateRunner,
    IReadOnlyDictionary<int, MigrationNote> Notes,
    string? ApplyBlockedReason = null)
{
    public bool ApplyAllowed => ApplyBlockedReason is null;
}

public static class SchemaCatalog
{
    public static readonly IReadOnlyList<SchemaDefinition> All =
    [
        new SchemaDefinition(
            Key: "arpayments",
            Title: "AR Payment Import",
            Purpose: "The Outlook tool that turns an ACH remittance email into P21 Cash Receipts import files. Nothing is used until the tool is enabled on Admin > Tools.",
            SchemaName: ArPaymentsTool.Schema,
            CreateRunner: ArPaymentsSchema.CreateRunner,
            Notes: new Dictionary<int, MigrationNote>
            {
                [1] = new("Creates the arpay schema: per-company profiles and their import defaults, per-user daily deposit counters, remembered payer-to-customer matches, and an audit table of every import attempt. Adds a disabled 'AR Payment Import' tool and two disabled starting profiles (stdair, kochair) with blank account numbers.",
                          "The tool stores its settings, deposit-number counters and audit trail here. The audit table's unique index is what stops the same email being turned into files twice. Additive only: nothing existing is changed, and nothing is switched on."),
            }),

        new SchemaDefinition(
            Key: "docs",
            Title: "Document Q&A",
            Purpose: "The chatbot that answers questions from SharePoint document libraries and cites its sources.",
            SchemaName: DocsTool.Schema,
            CreateRunner: DocsMigrationService.CreateRunner,
            Notes: new Dictionary<int, MigrationNote>
            {
                [1] = new("Creates the docs schema: knowledge bases, sync state, documents and their searchable passages, ingest events, and a trace of every question. Adds one disabled knowledge base ('Controls Manuals') and its disabled access tool.",
                          "Without these tables the Document Q&A pages cannot load. The sample knowledge base is created disabled so nothing is read from SharePoint until an administrator enables it."),
                [2] = new("Adds one optional column to knowledge bases naming which SharePoint app registration it syncs with.",
                          "Knowledge bases in different Microsoft 365 tenants (kochair.com, stdair.com) each need their own credential. Additive: one nullable column."),
            }),

        new SchemaDefinition(
            Key: "ductwork",
            Title: "Ductwork takeoff",
            Purpose: "HVAC drawing takeoff: jobs, drawings, detected items, reports, workers and their audit trail.",
            SchemaName: MigrationRunner.Schema,
            CreateRunner: () => new MigrationRunner(),
            Notes: DuctworkNotes(),
            // The module's database changes are deliberately kept out of production until it is merged (only additive, backward-compatible
            // changes may reach production before then). Applying all of these from a button would defeat that, so this page only reports.
            ApplyBlockedReason: "The Ductwork schema is deliberately not applied to production until the module is merged. Apply it as a planned step with evalcli migrate --yes (DUCTWORK_SQL pointing at the database). To allow a button here later, remove ApplyBlockedReason for this entry in SchemaCatalog."),
    ];

    public static SchemaDefinition? Find(string key) => All.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<int, MigrationNote> DuctworkNotes() => new()
    {
        [1] = new("Producers and provenance: which algorithm or model produced each result.", "Every detected item must say where it came from."),
        [2] = new("Evaluation harness: gold sets, scored runs, and a trigger that lets a holdout set be used once.", "Nothing reaches users without a measured score."),
        [3] = new("Jobs, membership, tags, workflow steps, permissions and the append-only audit log.", "A job is a whole development; this is the core record and its audit trail."),
        [4] = new("Single-editor lock with fencing tokens, and processing tasks.", "Stops two people overwriting each other's work on a job."),
        [5] = new("Building types and multipliers, detected entities with enforced provenance, and findings.", "Identical buildings are counted once and multiplied."),
        [6] = new("Evaluation-gated task bindings and an audit of instance-level settings.", "Controls which producer runs a task, and records every settings change."),
        [7] = new("Drawing intake: revisions, source files and resumable uploads.", "Large drawing sets are uploaded in pieces; SQL keeps keys, sizes and hashes while the bytes live in storage."),
        [8] = new("Sheets, the views on them, and include/exclude regions.", "Lets a repeated plan be read once and areas be left out of a count."),
        [9] = new("Review of detected items: revision counter, history of every change, room for hand-added items.", "Makes review and undo possible."),
        [10] = new("Interpretation rules and how findings are resolved.", "A finding is closed by a rule, an override or a waiver with a reason, never silently."),
        [11] = new("Hosted vision governance: per-run approvals, expiry and logging.", "Sending drawing content to a hosted model is a data-governance event."),
        [12] = new("Worker registry: which workers are alive and what they run.", "Lets an administrator see and drain workers."),
        [13] = new("Archive, purge and restore of finished jobs.", "Frees space while keeping the ability to bring a job back."),
        [14] = new("Issued reports with the hash of the state they were drawn from.", "Reports are permanent records of what was issued."),
        [15] = new("Allows PDF as a report format.", "Widens an allowed set only; existing rows stay valid."),
        [16] = new("Duct runs: an item can be a traced line, not only a box.", "Linear quantities are computed from the traced path. Three nullable columns."),
        [17] = new("Job products: the products a job's items are bought as.", "Gives counts a purchasable unit (for example a 25 ft bag)."),
        [18] = new("Waste allowance and rounding settings on the count sheet.", "A person's own settings shown beside the computed counts."),
        [19] = new("Subtotal areas: a marked area can be a named subtotal.", "Lets counts be split by room. One nullable column and a widened set of kinds."),
        [20] = new("Run layers: group traced runs and give each group a colour.", "Changes only how runs are shown, never what is counted."),
        [21] = new("An item can apply to every building type of the job.", "A riser drawn once can serve all buildings. One column with a default."),
        [22] = new("Attach an item to a parent item (a register grille on a boot).", "The attached item follows its parent. Two columns."),
    };
}
