# `--json` output

Every `wintrace` command that reads traces or a live window can print JSON with `--json`, for scripts, CI
steps and AI agents. Text output is for people and may change wording between versions; the JSON is the stable
contract.

## Versioning

`report`, `diagnose`, `summary`, `inspect` and `snapshot` print one object whose first field is `schemaVersion`:

```json
{ "schemaVersion": 1, ... }
```

- New fields can appear in any release, with the same `schemaVersion`. Ignore fields you don't know.
- `schemaVersion` goes up only when a field is removed, renamed or changes meaning. The CHANGELOG says what changed.
- `list --json` prints an array (one entry per trace), so it has no `schemaVersion`; it follows the same rules.
- Names are camelCase. Numbers use `.` as the decimal separator. Absent values are `null`.

Check the version before you rely on a field:

```powershell
$s = wintrace summary .\TestResults --json | ConvertFrom-Json
if ($s.schemaVersion -ne 1) { throw "Unexpected wintrace JSON version $($s.schemaVersion)" }
```

## Commands

| Command | Main fields |
|---|---|
| `list` | Array of `{ file, title, outcome, failingStep, error, ... }`, newest first. |
| `diagnose` | One line, nulls left out (fewer tokens): `outcome`, `cause`, `confidence` (`high` / `medium` / `low`), `summary`, `fix`, `step`, `stepName`, `component`, `target`, `group`, `location`, `errorType`, `error`, `evidence[]`, `locatorFix` (`callSite`, `old`, `new`, `oldValue`, `newValue`, `property`, `unique`, `matches`, `score`), `ui` (the part of the UI tree that matters, refs like `e15`), `uiElements`, `screenshot`, `capturedBySeq`, `next[]`. `cause` codes are listed in [ai-agents.md](ai-agents.md#debugging-a-failed-test-from-its-trace); new codes may be added. Exit code 1 when the test failed. |
| `summary` | `title`, `outcome` (`passed` / `failed` / `aborted`), `failureMessage`, `failedSteps`, `recoveredErrors`, `missedProbes`, `steps[]` (`seq`, `kind`, `name`, `target`, `group`, `durationMs`, `error`, `parentSeq`, `origin`, `component`, ...), `children[]` (child traces: `component`, `title`, `outcome`, `firstSeq`, `lastSeq`, `parentSeq`, ...). Exit code 1 when the test failed. |
| `inspect` | The step (default: the one where the test failed): `error`, `errorDetail`, `location`, `parentSeq`, `component`, `params`, `diagnostics`, `previousStep`, `otherWindows[]`, `similarElements[]`, `uiTree` (with `--tree`), `diagnosis` (`cause`, `confidence`, `summary`, `fix`, `locatorFix`; for the failing step). |
| `inspect --sizes` | `file`, `bytes` (size of the file), `parts[]` (`name`, `bytes`, `files`, `detail`), largest first: Playwright trace (with its screencast), video, UI snapshots, screenshots, events and metadata. |
| `report` | `report` (path of the .md), `traces`, `failed`, `clusters[]` (failures grouped by cause, each with `tests[]`), `failedWithoutTrace`, `passingAgain`, `trx`. |
| `snapshot` | `sessionId`, `elementCount`, `elements[]` or `matches[]` (with `--find`), `verify[]` (with `--verify`). |

## Locators

`inspect` (`similarElements[]`) and `snapshot` (`elements[]`, `matches[]`) suggest a locator for each element,
checked against the rest of the UI tree:

| Field | Meaning |
|---|---|
| `locator` | Appium C# code: `MobileBy.AccessibilityId("...")`, `By.Name("...")`, an XPath on the control type and its properties, or `FindElement(<parent>).FindElement(<child>)` when the element is only unique inside a parent. |
| `locatorUnique` | `true` when the locator matches only this element (within the parent, for a scoped one). |
| `locatorMatches` | How many elements the locator matches. More than 1 means `FindElement` takes the first, which may be the wrong one. |
| `locatorNote` | Why a longer form was chosen, such as `By.Name("Edit") matches 3 elements`. `null` for the plain form. |

The check uses the captured tree only, so an element that appears later (a popup, a lazy-loaded row) can still
make a "unique" locator ambiguous at run time. `wintrace snapshot --verify <locator>` measures it on the live app.
