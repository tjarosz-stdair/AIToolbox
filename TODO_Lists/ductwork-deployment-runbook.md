# Ductwork Takeoff: deployment runbook

How to take the `feature/hvac-takeoff` work from a repository to a working site, and keep it running. Written for the person doing the
deployment. Every step says how to check it worked; the quickest check is always the **Ductwork status page** (`/Ductwork/Status`,
administrators only). It runs the readiness checks for you, names what is wrong and says what to do, so run it after each step.

Nothing in this document is a secret. Keys, passwords and connection strings are written as `<placeholders>`; keep the real ones in
`appsettings.Production.json`, environment variables or the machine's secret store, never in the repository.

## 0. Decide these first

| Decision | Why it matters | Where it stands |
|---|---|---|
| **PyMuPDF licence** | The worker's PDF reading uses PyMuPDF, which is AGPL or a commercial licence from Artifex. A hosted service used by people outside the company is the case the AGPL's network clause is about. | Open. The question to Artifex is drafted in `TODO_Lists/Atrifex-PyMuPDF-license-inquiry.md` and has not been sent. Settle it before an outside party uses the site. The sidecar keeps PyMuPDF behind one module (`pdf_layout.py`), so it can be replaced. |
| **PDF writing library** | The PDF count sheet uses PDFsharp-MigraDoc, pinned to **6.2.0**, the last MIT release. 6.3 and later are AGPL and refuse to run without a licence key. | Settled. Do not upgrade that package without a licence decision. |
| **Where the files live** | Drawings and archives are the only copy of people's work. | Choose backed-up storage with room (section 4). |
| **Who gets in** | The tool needs approval per user unless opened to everyone. | Section 5. |
| **Which machine runs the worker** | It needs Python and PyMuPDF, and it can reach the site over HTTPS. It holds no database access and no provider keys. | Section 6. |

## 1. The order, at a glance

| # | Step | Who | Check on the status page |
|---|---|---|---|
| 1 | Build and deploy the web app | you | page loads |
| 2 | Apply the database schema (once, deliberately) | you, as a database owner | "Database schema is current" |
| 3 | Give the app's database login the grants it needs | you, as a database owner | no "failing archive" warning later |
| 4 | Configure storage and settings | you | "Drawings folder is writable", "Archive folder is writable" |
| 5 | Grant people access and name a Job Manager | admin | "Ductwork Takeoff is enabled", "Job Manager(s)" |
| 6 | Install the worker | you | "worker(s) online" |
| 7 | Record evaluation runs and switch on the kinds of work | you, then an admin | "kind(s) of work switched on" |
| 8 | Run one real job end to end | you | nothing stuck |

Steps 2 and 3 can be done before the new app is deployed. The migrations only add things, so the old build is unaffected.

## 2. Build and deploy the web app

1. Merge `feature/hvac-takeoff` into `main` when you are ready for it to reach production.
2. Publish `AIToolbox.Web` (`dotnet publish AIToolbox.Web -c Release`). The server needs the **.NET 10 ASP.NET Core Hosting Bundle** for IIS.
3. In IIS, turn on the **WebSocket Protocol** feature for the server. Live progress uses it. Without it the pages still work (SignalR
   falls back to long polling), only less tidily.
4. Uploads go in pieces of 8 MB by default, which fits IIS's default request limit of about 28 MB. If you ever raise
   `Ductwork:UploadChunkBytes` above roughly 24 MB, raise `maxAllowedContentLength` in `web.config` to match (the largest piece the app
   accepts is 24 MB and the largest request 32 MB).
5. **WebDAV.** IIS's WebDAV module answers `PUT` and `DELETE` with a **405** before the app sees them, which breaks uploading drawings (pieces are sent with `PUT`), cancelling an
   upload, and every edit in the workbench. `AIToolbox.Web/web.config` removes the module for this site only, and publishing keeps those lines. If a site was published
   without it, add `<remove name="WebDAVModule" />` under `<modules>` and `<remove name="WebDAV" />` under `<handlers>` (before the `aspNetCore` handler) in the deployed `web.config`.
6. Deploy. The app registers the tool on start (`DatabaseInitializer` adds `DuctworkTakeoff` to the tools list, switched off); it does **not** touch the
   ductwork schema unless `Ductwork:RunMigrationsOnStartup` is turned on, which it should not be.

## 3. The database

### 3.1 Apply the schema (once, on purpose)

The schema is 20 migrations (`ductwork` schema, tables only: no stored procedures, functions or views). They are additive and checksummed; applying
them twice is safe, and changing an applied migration is refused.

From a machine with the repository and a login that can create objects in the database:

```powershell
$env:DUCTWORK_SQL = "Server=<server>;Database=<database>;Integrated Security=true;TrustServerCertificate=true"
dotnet run --project AIToolbox.Ductwork.EvalCli -- migrate --yes
# or, from a published copy:  AIToolbox.Ductwork.EvalCli.exe migrate --yes
```

It prints which migrations it applied. `evalcli` never prints the connection string. Clear the variable afterwards
(`Remove-Item Env:DUCTWORK_SQL`).

Take a backup first. Rolling back means restoring it: migrations have no "down".

**Migrations 0016 (duct runs), 0017 (job products), 0018 (count settings), 0019 (subtotal areas), 0020 (run layers) 0021 (items for all building types: `Entity.AppliesToAllBuildingTypes`) and 0022 (registers attached to boots: `Entity.ParentEntityId`, `SizeFollowsParent`) must be applied before the web build that uses them is deployed.** The new build reads new columns on `ductwork.Entity` (`PathJson`, `PacksOverride`, `PackFlagAck`, `JobProductId`) and new tables (`ductwork.JobProduct`, `ductwork.JobCountSetting`, `ductwork.TotalLineSetting`), so running it against a database without 0016 breaks every item list. The older build is unaffected by either (additive; the only other change widens one CHECK to allow the revision action `Rescaled`), so apply the migration first, then publish. 0019 adds `ductwork.SheetRegion.Label` and the kind `Subtotal` (the Kind column is widened from 7 to 10 characters and its CHECKs are dropped and re-created, so existing rows are unchanged); the new build reads `Label` when it lists sheets and builds the count sheet, so it fails the same way without 0019. 0020 adds `ductwork.RunLayer` and `ductwork.Entity.RunLayerId` (nullable, additive); the item list reads `RunLayerId`, so without 0020 every item list fails the same way.

### 3.2 Give the app's login the grants it needs

The app connects as the login in `ConnectionStrings:AITools`. If that login is already `db_owner`, skip this. If it is a restricted login, it needs, on the
`ductwork` schema:

```sql
GRANT SELECT, INSERT, UPDATE, DELETE, ALTER ON SCHEMA::ductwork TO [<app login's database user>];
```

`UPDATE` also covers the sequence that numbers edit locks. `ALTER` is needed for **one** thing: restoring an archive. A restore bulk-copies a job's rows
back with their original ids and checks constraints, and the database insists on `ALTER` for that.

This list is not guesswork. `LeastPrivilegeTests` runs the app's work (jobs, locks, tasks, results, count sheet, status, progress and an
archive-purge-and-restore round trip) as a user holding exactly these grants, and fails if one is missing. Without `ALTER`, everything works except
restore, which fails quietly and retries. The status page flags that case ("An archive or restore is failing and being retried") and names the grant.

## 4. Storage and settings

### 4.1 Folders

Create two folders on **backed-up** storage with room, outside the app's own folder:

| Setting | What is kept there | Notes |
|---|---|---|
| `Ductwork:ArtifactRoot` | Uploaded drawings (and the issued report files) | Grows with every job. Archived-and-purged jobs free database space, not these files, until they are archived. |
| `Ductwork:ArchiveRoot` | Archive zips | **The only full copy of a purged job.** Never deleted automatically. Back it up. |

Give the app pool's identity **modify** rights on both, for example:

```powershell
icacls "<folder>" /grant "IIS AppPool\<app pool name>:(OI)(CI)M"
```

Left blank, both default to folders under the app's `App_Data`, which a redeploy can replace. The status page warns when it sees that.
It also writes and deletes a small test file in each folder, so "writable" means writable, and warns below 10 GB free (a problem below 1 GB).

### 4.2 `appsettings.Production.json`

Only what you need to change. Defaults are shown in the reference at the end.

```json
{
  "Ductwork": {
    "ArtifactRoot": "<D:\\ductwork\\drawings>",
    "ArchiveRoot": "<D:\\ductwork\\archive>"
  }
}
```

Leave `Ductwork:RunMigrationsOnStartup` off, and leave hosted vision off until someone has decided it should be on (section 9).

## 5. People

1. **Tool access.** The app registers *Ductwork Takeoff* on its first start **switched off** and set to "requires approval", so nobody can open it until you decide.
   Under **Admin, Tools** (`/Admin/Tools`), edit *Ductwork Takeoff*: tick **Enabled**, and either add the users who should have it to its allow list or set
   its access to open to every signed-in user. Users with access see a Ductwork tile on the home page, which opens `/Ductwork`. The status page says "Ductwork Takeoff is switched off"
   until this is done.
2. **Job Managers.** On the Ductwork settings page (`/Ductwork/Admin`), **Job Managers** card, add at least one. A Job Manager can archive and restore any job
   and sees every job's owner and state on the Archives page, never a job's contents.
3. **Administrators** already see the Status page, the settings page and the Archives page.

## 6. The worker

The worker is a Windows service (or console app) that claims tasks from the site, does the heavy drawing work, and returns results. It has **no database access and
no provider keys**; all it holds is one API key.

1. **Python.** Python 3.11 or newer on the worker machine, then:

   ```powershell
   python -m pip install pymupdf rapidocr-onnxruntime numpy
   ```

   `pymupdf` is required (see the licence decision in section 0). `rapidocr-onnxruntime` and `numpy` are needed only to read title blocks on drawings whose text is drawn
   as outlines rather than text; without them such pages are reported as unreadable rather than guessed.
2. **The sidecar.** Copy the repository's `ductwork-sidecar` folder to the worker machine (for example `D:\ductwork\sidecar`). `Sidecar:Directory` points at that
   folder, the one that contains the `ductwork_sidecar` package.
3. **The key.** On the Ductwork settings page, **Workers** card, choose **Create worker key**. It makes an API consumer holding exactly the two scopes a worker needs
   (`ductwork:worker` and `tool:DuctworkTakeoff`) and shows the key **once**, with the settings ready to paste. Copy it somewhere safe immediately.
4. **Publish and configure.**

   ```powershell
   dotnet publish AIToolbox.Ductwork.Worker -c Release -o D:\ductwork\worker
   ```

   In `D:\ductwork\worker\appsettings.Production.json` (or environment variables such as `Worker__ApiKey`):

   ```json
   {
     "Worker": {
       "ServerUrl": "https://<your site>/<path prefix if any>/",
       "ApiKey": "<the key from the previous step>",
       "WorkerName": "<a name for this machine>",
       "MaxConcurrency": 2,
       "Sidecar": {
         "PythonPath": "<full path to python.exe>",
         "Directory": "<D:\\ductwork\\sidecar>",
         "ReadTextLessTitleBlocks": true
       }
     }
   }
   ```

   `ServerUrl` includes the site's path prefix. Leave `EnableFakeHandler` **off**: it invents detections and the status page warns if a worker has it on.
5. **Run it as a service.**

   ```powershell
   sc.exe create "AIToolbox Ductwork Worker" binPath= "D:\ductwork\worker\AIToolbox.Ductwork.Worker.exe" start= auto
   sc.exe start "AIToolbox Ductwork Worker"
   ```

   Run it under an account that can read the sidecar folder and write its `scratch` folder.
6. **Check.** The Workers card shows it Online within a minute, and the status page says "1 worker(s) online". If the server and worker speak incompatible contract versions the worker logs
   a critical error and stops without claiming anything: upgrade the worker first (see section 8).

One worker process serves one site. Several sites need several processes, each with its own key.

## 7. Evaluation runs and switching on the kinds of work

A kind of work can only be queued once an administrator binds it to a detector that has an **evaluation run**: a recorded measurement against checked answers. Until then
the Run buttons do not appear. Three kinds exist:

| Task type | What it does | Family |
|---|---|---|
| `identify-sheets` | Reads each page's title block: number, title, discipline, kind, and its views | sheet reader |
| `read-schedules` | Reads equipment schedules and counts each scheduled mark on the plans | schedule reader |
| `detect-residential-labels` | Counts boots, fans and grilles on residential unit plans from their labels | label counter |

### 7.1 What an evaluation run needs

- A **gold file**: what is right, as a list of items (`buildingType`, `type`, `size`, `quantity`).
- **Result files**: what the detector says, as result manifests, all from one detector.
- `evalcli` scores them, stores the gold set under a name (never replaced), and records the run.

Customer drawings and counts are **not** in the repository and must not be. `ductwork-sidecar/tools/eval_inputs.py` builds both files from paths you give it:

```powershell
cd ductwork-sidecar
$env:PYTHONPATH = "."
python tools/eval_inputs.py sheets      <plan.pdf> <audit-evidence.json> <out dir>
python tools/eval_inputs.py schedules   <plan.pdf> <audit-evidence.json> <out dir>
python tools/eval_inputs.py residential <plans folder> <quantities worksheet.csv> <plan-to-worksheet map.json> <out dir>
```

Each writes `<out dir>\gold.json` and `<out dir>\pred\*.json`. (`audit-evidence.json` is the audited output of the earlier engine for the same plan set; the map is a small JSON file
tying each plan file to its row group in the worksheet. The format is in the script's header.)

### 7.2 Record them

With `DUCTWORK_SQL` set as in 3.1, for each of the three, substituting its gold name, task key and family:

```powershell
evalcli gold-import --name "<unique gold name>" --role Development --file <out dir>\gold.json --notes "<what this is>"
evalcli record --gold "<unique gold name>" --task-key identify-sheets --family ScheduleNote --pred-dir <out dir>\pred
evalcli runs
```

| Task type | `--task-key` | `--family` |
|---|---|---|
| `identify-sheets` | `identify-sheets` | `ScheduleNote` |
| `read-schedules` | `read-schedules` | `ScheduleNote` |
| `detect-residential-labels` | `detect-residential-labels` | `LabelFlagCount` |

`--role` is one of `Development`, `Holdout` or `Regression`. **A Holdout gold set is spent by its first run and refused afterwards**, so use it only for a deliberate, once-only
final measurement. Use `Regression` when the "gold" is the earlier engine's output rather than a person's count, and say so in `--notes`.

**Be honest about what the first numbers mean.** The figures recorded during development were: residential labels 91.0% precision and 80.4% recall against the earlier engine's
audited worksheet (a regression set, not a person's count); sheet reader 94.4% and 94.4% on one reference plan set; schedule reader 100% on the set it was tuned on, which shows it works there
and says nothing about other sets. They are enough to bring the site up. They are not accuracy claims. A person-made gold set is the next piece of real evidence.

### 7.3 Switch them on

On the Ductwork settings page, **Enabled kinds of work** card, **Switch on a kind of work**: type the task type, pick the detector, pick the evaluation run that measured it, and leave "sends drawing content to a
hosted model" **off**. Do this for each of the three. The Detection tab of a job now offers them. The status page shows "3 kind(s) of work switched on" and warns if no online worker can do one of them.

## 8. Upgrading

- **Worker first, then the site.** The server refuses a worker whose contract version it cannot accept, so upgrade the worker before the site.
- **To stop the worker without losing work**: on the Workers card choose **Drain** (or create an empty file named `drain` next to the worker's `scratch` folder). It finishes what it has and takes nothing
  new. Stop the service when its running count reaches zero, upgrade, start it, then **Resume**.
- **Database**: apply new migrations before or with the new site (section 3.1). They are additive.
- **Status page after every upgrade.** It flags a schema that is behind ("Database schema is behind this version of the app") or ahead.

## 9. Things that are off on purpose

- **Hosted vision.** Off. When on, drawing content can leave the server with a named person's approval, inside the policy's limits. Nothing in the three kinds of work uses it.
- **Migrations at startup.** Off. The schema changes only when you apply it.
- **The fake detector.** Off. It exists to exercise the pipeline in development.

## 10. Your first real job (do this before telling anyone it is live)

Sign in as a normal user, not as the account you set it up with.

1. Open **Ductwork** from the home page tile. Create a job and upload a real drawing set (a small one first). Watch the upload finish.
   Once the files are stored, the page asks a worker to read their sheets and shows its progress (the **identify-sheets** task, which must be switched on). Use a **new** job for this: pages recorded by the browser's basic fallback are not re-read.
2. **Setup**: add the building types and confirm their multipliers.
3. **Detection**: run `identify-sheets`, then the others. Watch the progress move live (it should without refreshing).
4. **Review**: open a sheet, check the outlines sit on the drawing, verify one item, reject one, add one by hand, undo one.
5. **Count sheet**: check the numbers against what you expect, and download the Excel and PDF drafts.
6. **Complete the job.** Check the issued Excel, PDF and web page files exist and are marked final or "NOT FINAL" correctly.
7. **Archive** the job (as an owner or Job Manager), then **restore** it, and confirm the count sheet is unchanged. This is the step that needs the `ALTER` grant.
8. Watch the status page throughout: tasks running, you as a person on the job, the job in process, and afterwards the job in the past-jobs statistics.

Every earlier feature turned up problems the first time it ran for real. Expect some, and note each one.

## 11. Troubleshooting

| What you see | Likely cause | What to do |
|---|---|---|
| Run buttons are missing on the Detection tab | No kind of work switched on | Section 7. The status page says "No kind of work is switched on". |
| Work stays "Waiting" | No worker online, or none offers that task type | Status page, Workers and Detection checks. Check the service is running and `ServerUrl` and the key are right. |
| Worker logs "incompatible contract version" and stops | Site and worker are different major versions | Upgrade the worker (section 8). |
| Worker gets 401 or 403 | Key wrong, disabled, or missing a scope | Create a new key from the Workers card; it holds the right scopes. |
| "Drawings folder cannot be written" | App pool identity lacks modify rights, or the path is wrong | Section 4.1. |
| Dropping a file gives a **405** | IIS's WebDAV module is answering `PUT`/`DELETE` | Section 2, step 5: remove the module in the site's `web.config`. |
| "This job already has N uploads in progress" | Uploads left open by a closed page or a failed request count against the job's limit (5) | Open the Drawings tab: the **Uploads in progress** card lists them with **Cancel** and **Resume**, and **Clear N stalled** cancels the ones that have stopped. Any that has not moved for 10 minutes is also cleared automatically the next time a file is added. |
| Upload fails | The row says why and offers **Retry** (carries on the same upload from where the server has it) and **Discard** (cancels it on the server) | Fix the cause, then Retry. |
| Upload fails with 413 | A request limit smaller than the upload piece | Section 2, step 4. |
| Restore keeps retrying with "you do not have permissions" | The app's database login lacks `ALTER` on the `ductwork` schema | Section 3.2. The status page names it. |
| Progress does not update live | WebSockets off, or a proxy blocks them | Section 2, step 3. The pages fall back to polling every few seconds, so nothing is lost. |
| Pages show no title block for some sheets | The text is drawn as outlines and OCR is not installed on the worker | Install the OCR packages (section 6, step 1). |
| PDF count sheet fails to render | The server lacks the Arial font | Install it, or tell me: a font resolver is needed on a non-Windows host. |
| The review screen shows a red "not all items shown" notice | The job has more items than the screen holds (`Ductwork:ReviewMaxItems`, default 50,000) | The count sheet and reports still include everything. Raise the limit if the browsers can take it. |

## 12. Settings reference

| Setting | Default | What it does |
|---|---|---|
| `Ductwork:RunMigrationsOnStartup` | off | Apply the schema when the app starts. Leave off. |
| `Ductwork:ArtifactRoot` | `App_Data\ductwork` | Where drawings and issued reports are kept. |
| `Ductwork:ArchiveRoot` | `App_Data\ductwork-archive` | Where archive zips are kept. |
| `Ductwork:MaxPageSize` | 5,000 (100 to 20,000) | The most items one page of a list can carry. |
| `Ductwork:ReviewMaxItems` | 50,000 (1,000 to 500,000) | The most items the Review screen holds in the browser. Beyond it the screen says so in red. |
| `Ductwork:MaxResultBytes` | 100 MB | The largest result a worker may submit for one task. |
| `Ductwork:MaxUploadBytes` | 1 GB | The largest single drawing file. |
| `Ductwork:UploadChunkBytes` | 8 MB (64 KB to 24 MB) | The piece size the browser uploads in. |
| `Ductwork:UploadSessionHours` / `MaxOpenUploadsPerJob` | 24 / 5 | How long an unfinished upload is kept, and how many a job may have open. |
| `Ductwork:UploadStalledMinutes` | 10 (1 to 240) | Minutes without a piece before an open upload counts as stalled. Stalled uploads show as such, and are cleared when a job needs the room. |
| `Ductwork:LockExpirySeconds` / `LockHeartbeatSeconds` / `TakeoverTimeoutSeconds` | 60 / 15 / 60 | The single-editor lock. |
| `Ductwork:TaskLeaseSeconds` / `TaskRetryBackoffSeconds` | 120 / 15 | How long a worker may be quiet before its task is taken back, and the base delay before a retry. |
| `Ductwork:ArchivePurgeBatchRows` | 2,000 (100 to 20,000) | Rows removed per statement when purging a job. |
| `Worker:MaxConcurrency` | 2 | Tasks the worker runs at once. |
| `Worker:TaskTimeoutMinutes` | 30 | The longest one task may run. |
| `Worker:Sidecar:PageTimeoutMinutes` | 10 | The longest one page may take in the Python process. |
| `Worker:Sidecar:ReadTextLessTitleBlocks` | on | Use OCR for pages without a text layer (slower; only those pages). |

## 13. Not covered here

- **A full security review** for outside users (deferred until after the SaaS conversion).
- **Per-task memory and scratch-folder limits on the worker**, and **worker health alerting**. Until then, watch the status page and the worker's own log.
- **A per-sheet fallback in Review** for jobs past `Ductwork:ReviewMaxItems`. Nothing measured is near the limit; it is built when a real job needs it.
- **Silent list limits elsewhere**: the audit log (5,000), the jobs list (500) and a member's job list (200) cut off without saying so.
