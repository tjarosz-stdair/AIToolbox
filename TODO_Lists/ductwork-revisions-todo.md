# Ductwork takeoff: revisions to decide with the end user

Status: **nothing here is built.** These came out of the first real job (Willowood, sheet M1.5). The plan is to review them with the estimator who will use the tool, then build what they confirm.

Nothing customer-derived belongs in this file; examples are described, not copied.

## Progress (revision slices, in the order of the approved plan)

- **S1 done (local):** Edit sheet dialog (title, number, kind, discipline, include in takeoff) on Review and on the Drawings tab; reason shown for every left-out sheet and a summary line; "In scope" relabelled "Include in takeoff"; Review can show left-out pages and opens one named from the Drawings tab. Section 2b is built.
- **S2 done (local):** Review has a Layers control listing the PDF's layers (for example the added markup); a layer can be hidden, the choice is remembered by name in the browser and never changes the file or the count. A layer the file itself hides is left alone.
- **S3 done (local):** duct runs. A traced line is an item: Trace run tool on Review (live length, double-click or Enter to finish, Backspace takes back a point), length measured on the server from the line and the scale of the view it starts in (never typed, never assumed), measured again when that view's scale changes, drawn and selected as a line, re-traceable. Migration 0016 (additive) adds `PathJson`, `PacksOverride`, `PackFlagAck`; the last two are used by S5. A scale cannot be cleared while runs depend on it, and a rescale cannot be undone (change the scale back).
- **S4 done (local):** the job's product list (migration 0017, additive): Products card on Setup (add, edit, switch off), a product select with "Add new product..." in the Correct and Trace dialogs (only products sold in the item's own unit are offered), mapping through `POST products/assign` and the item edit (audited, one revision per item, undoable), an `IProductCatalog` seam for the later P21 lookup (products already carry `Source`, item code and a snapshot). The per-line mapping dropdown on the Count sheet comes with S5, where that page changes.
- **S5 done (local):** totals with a waste allowance (job default and per line), packs from the mapped product, and flags. Each traced run is rounded up to whole packs unless the person sets its packs (down or up); more than the job's threshold left over (default 15%) is an orange triangle, packs too few to make the run is red; **Accept** turns a flag grey and it comes back if the length, packs, pack size, allowance or threshold changes. Product can be chosen for a whole line on the Count sheet ("Add new product" included). Everything is labelled as an estimate and never changes a count, `IsFinal` or a total; Excel, HTML and PDF carry the extra columns and a "Runs to look at" list. Migration 0018 (additive).

All slices of the approved plan are built locally. Still open for the end user: colour and green-square meanings, where lengths come from on a normal job, bag-rounding preferences in practice, the 12x24 grille discrepancy, and whether a layer-reading or black-ink detector is wanted.

## 0. Finding that changes the picture: the coloured lines are not the designer's drawing

On the Willowood M1.5 PDF:

- The untouched page (p1) has one producer (PDFium), no optional-content layers and no coloured duct lines.
- The M1.5 page was rewritten afterwards by a JavaScript PDF library (pdf-lib) and carries **two added layers**, named after the building ("... Dryer" and "... Layout 1").
- **All** the purple strokes (7), **all** the pink strokes (5), the green thin outlines and the **38 cyan filled squares** live only in those two layers. There are none outside them.
- The legend page was produced by a different, programmatic generator (a canvas library), not by a drafting tool.

So the pink/purple lines, the squares and the legend are an earlier tool's markup of the drawing, not part of the engineer's drawing. (The legend's own swatches use the same cyan as the squares; they only look green in the viewer's rendering.)

Consequences:

1. The legend totals matching our measured lengths to 0.01 ft proves the markup and its legend agree with each other. It does **not** prove either is right about the real building. The legend is a *reference output of another tool*, not human-verified truth.
2. We cannot rely on those layers existing. A real job will usually arrive as the engineer's plain PDF, with none of the coloured lines. The measurement has to work from the drawing itself, or have a person trace the runs.
3. When the layers *are* present they are useful: a cheap, exact source of candidate runs, and a way to compare our own measurement against another tool's.

## 1. Questions for the end user

1. Where do duct lengths come from on a normal job: drawn on the plan, traced by hand on a plan-viewer, or inferred from the layout? Is it ever a plain PDF with no markup?
2. Who made the coloured markup and legend on the sample set? Is it a process they trust, and do they want us to read it, ignore it, or compare against it?
3. Do the cyan squares mean anything to an estimator (run end, connection point, take-off point)? We do not know.
4. Do colours mean the same thing across designers and jobs? On the sample, colour does **not** identify duct type: the same colour covers a 7in flex run and a 4in dryer duct, and another colour covers 4in flex and 6in exhaust pipe.
5. The sample legend says 2 of one 12x24 return grille where the worksheet says 1, and lists "4x10x7 SA 7 EA" against the worksheet's "4x10x7 Boot 6 EA". Which is right? (Check against the drawing by eye.)
6. Flexible duct is sold in about 25 ft bags. Do they want only the length, or length plus a labelled "about N bags" figure? The tool's principle is counts without waste allowance or order quantity, so any rounding must be clearly informational.
7. Per run or per total? Recommendation: a list of individual runs (each can be checked, rejected or corrected, like any other item), with totals by type and by building type.
8. Which other things does the estimator count that we do not? The sample legend lists roof jacks, a roof cap, a dryer box and duct-board take-offs, and the detector counts none of them.

## 2. Proposed changes (pending answers above)

Ordered by the dependency, not by priority; priority is for the user to set.

A. **Duct runs as measurable items (the main slice).**
   - A run is a polyline with a length, a size/type and an owning view.
   - Length is the path length in points / 72 x view scale ratio / 12 (feet). The scale must be confirmed by a person for the view; never assumed. (On the sample the scale was 1:48; the measured runs reproduced the legend exactly.)
   - Needs an additive path-geometry field on the item contract and an additive DB column (production rule: additive only).
   - Review UI: runs must be clickable and highlighted as a line, not a box; each shows its length; editable.
   - Source of runs, in order of value: (i) trace by a person in the viewer (always possible); (ii) read from added markup layers when present (exact, cheap); (iii) detect from the engineer's plain drawing (hard, needs evidence from real jobs before any promise).
B. **Run type/size classification.** From what the run connects to (a boot of known size, an exhaust fan, a dryer box) and from nearby labels. Colour must not be used as the key. A person confirms the mapping once per building type.
C. **Totals and bags.** Totals per type per building type, multiplied by the building-type multiplier like other counts. Optional labelled bag conversion per question 1.6.
D. **Evaluation for lengths.** Needs gold set made by a person, not by the other tool's legend. Legend totals may be used as a cross-check only, clearly labelled as another tool's output.
E. **Items the detector does not count** (question 1.8): roof jacks, roof cap, dryer box, duct-board take-offs. Family D (symbols/air devices) work, after the user lists what matters.
F. **Legend / worksheet discrepancy** (question 1.5): confirm by eye; if the detector is wrong, add the case to the development gold set.
G. **Markup layers as a data source.** Optional-content layers and their names are readable and free. Decide whether the sheet reader should record "this sheet has added markup layers (names)" so a person is told, and the duplicates of its geometry are not counted as drawing content.

## 2b. Editing a sheet's details from where you are looking at it (user request, first real job)

Problem: after identify-sheets, a sheet's title, number and kind can only be changed on the **Drawings** tab, but that tab cannot show what is on the sheet; its **Open** button jumps to the Review tab. So a person has to look on one tab and edit on another.

Wanted:

1. An **Edit sheet** button (modal) on the Review tab, next to the sheet being viewed, that edits **Title, Sheet number and Kind**, and also **In scope** (see below). Keep the Drawings tab's inline editing as well. The modal saves through the same sheet-update endpoint, so the audit trail and the edit lock apply unchanged; nothing new is needed on the server for this.
2. Consider the same modal from the Drawings tab row so both tabs offer one editor.
3. Discipline is also read and editable today (not shown on the Drawings tab as a column). Decide whether the modal should show it, since it feeds the in-scope default.

**What "In scope" means (answer for the user):** it says whether a page is part of the takeoff. The checkbox is on automatically for a page with no discipline named or a mechanical/HVAC one, and off for pages of other disciplines (architectural, electrical, and so on) and for duplicate copies of a page. A page that is **not** in scope is:
- left out of the Review tab's sheet list (so you cannot review or edit its items there),
- skipped by the detectors (residential labels, schedule reading),
- not offered for hosted vision,
- not offered for building-type view assignment on the Setup tab.
A person can switch it back on at any time, including for a duplicate.

**Found on the second job (an 8-file set):** four of the files were electrical sheets (their numbers begin with E, discipline read as Electrical), and they arrived with In scope off. That is the rule working as designed, but nothing on the screen said so, and it looked like a fault of the later uploads. Add a visible **reason** to every out-of-scope sheet ("Electrical sheet", "Same content as sheet X"), a count line on the Drawings tab ("4 of 8 pages are out of scope: 4 electrical"), and a one-click "include anyway". Whether mixed-discipline sets should default electrical pages out at all is a question for the end user (they may want a one-line setting).

Design point to settle with the end user: because out-of-scope sheets are hidden from Review, putting the checkbox only "raw on the Review tab" would hide the sheet the moment it is switched off, leaving no way to switch it back on from there. Options: (a) the modal on Review, with a confirm that the sheet will disappear from the list, and a "show out-of-scope sheets" toggle in the sheet picker; (b) keep the checkbox on the Drawings tab only and put it in the modal too. Recommendation: (a) plus the modal. Also consider a clearer label than "In scope" (for example "Include in takeoff") with a tooltip giving the above.

## 3. Smaller revisions already known

- Upgrade browser-recorded placeholder pages in place (today a job that already holds them keeps them; a new job is the workaround).
- Sheet-reader weaknesses: a notes sheet's title taken from a detail; legend titled "1 of 1"; a stray calc-line view on the M0.1-type sheet.
- Silent limits still present: audit log (5,000), jobs list (500/200); per-sheet Review fallback past 50,000 items.
- Worker health alerting and per-task caps.
- Calibration loader (scale per view) once measurement exists.

## 3b. Marked areas (done, local)

- **Areas now do something.** Before this, "Leave this area out" and "Count only this area" were drawn and stored but nothing read them: they never changed a count. Now the count sheet reads them. An item completely inside a left-out area (a run: the point halfway along it) is counted as Excluded while the area exists, and counts again when the area is removed. On a sheet with a count-only area, items not completely inside one are left out; other sheets are untouched. Leaving out wins over count-only. Undecided and factory-furnished items are never touched. No item is edited: it is computed, so removing the area undoes it.
- **Subtotal areas** (third option in Mark area, migration 0019, needs a name): the same lines as the job totals for the items inside the area, multiplied out by building type as usual, shown as an indented, named group under the totals on the Count sheet, CSV, Excel, HTML and PDF. The items are also in the job totals: it is a part of the whole. An unconfirmed multiplier makes the area's line to be determined, like any other.
- **Removing an area:** an Areas (n) control in the Review toolbar lists the areas on the sheet with Remove (the old list only showed in the Details pane while nothing was selected). Subtotal areas show their name on the sheet.
- The Count sheet has an "Areas marked on the drawings" note under the totals saying how many items each area left out or contains, so a left-out item is never quietly missing.
- Not done: clicking an area on the sheet to select it; editing an area's name or outline (remove and redraw); an item that straddles an area edge is deliberately in none.

## 3c. Run layers (done, local)

- Every traced run is on a **layer**: a named colour group for the job (migration 0020, `RunLayer`, `Entity.RunLayerId`). When a run is created it goes on the layer named after its type and size ("Flex duct 4in"), made on first use with the next colour from a palette; that is a one-time sorting at creation, nothing re-sorts it later. It can be put on any other layer in the Add run dialog (Layer) or later with Correct (Layer), and the move is a normal revision that can be undone.
- The Layers button in the Review toolbar now lists the PDF's own layers and the job's run layers together. Each run layer has a show/hide box (this browser only, remembered per job), a colour picker and a name (saved with the job, audited), the number of runs on it and Remove (only when it has none). Runs are drawn in their layer's colour; the item card and the tree show it too.
- Layers only change how runs look. They never change a count, a subtotal or a report. Hiding a layer hides its runs on the sheet only.
- Not done: bulk-move several selected runs to a layer; showing layer names on the reports; a layer for items that are not runs.

## 3d. Registers on boots (migrations 0021, 0022)

- 0021: an item can apply to **all building types** (`Entity.AppliesToAllBuildingTypes`): counted once in each type's block times that type's multiplier; unconfirmed multiplier keeps it TBD.
- 0022: an item can be **attached to a parent** (`ParentEntityId`, `SizeFollowsParent`). A register grille is an ordinary item attached to its boot; it keeps its own type, finish (stored in Model), product, layer and review state and takes the boot's place, building types, quantity multiple, counted-or-not state and (when it follows) the boot face as its size **at read time** (`Counting/Registers.cs`, applied in `EntityRepository.ListAsync`; edit paths read raw rows).
- One button (tree pane) attaches a register to every live boot that has none (`POST registers/attach`, idempotent, one audit event); a boot card can attach one to a single boot. "No register on this boot" = reject its register (the boot then counts as having one on purpose).
- On the sheet a register is a small grille mark on its boot (solid blue counted, dashed grey off); the boot's tree row and card say whether it has one. Registers are not boxes of their own.
- Limits: re-running detection adds boots again (existing behaviour) so run the button again; a register's quantity is one per boot (not editable in Correct).

## 4. Not to be touched meanwhile

- The Lex plan set stays the untouched holdout: never used for gold, evaluation or tuning.
- Sample drawings stay outside the repo (`ductwork-eval` folder and the sample-jobs folder).
