# `--json` output

Every `wintrace` command that reads traces or a live window can print JSON with `--json`, for scripts, CI
steps and AI agents. Text output is for people and may change wording between versions; the JSON is the stable
contract.

## Versioning

`report`, `summary`, `inspect` and `snapshot` print one object whose first field is `schemaVersion`:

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
| `summary` | `title`, `outcome` (`passed` / `failed` / `aborted`), `failureMessage`, `failedSteps`, `recoveredErrors`, `missedProbes`, `steps[]` (`seq`, `kind`, `name`, `target`, `group`, `durationMs`, `error`, ...). Exit code 1 when the test failed. |
| `inspect` | The step (default: the one where the test failed): `error`, `errorDetail`, `location`, `params`, `diagnostics`, `previousStep`, `otherWindows[]`, `similarElements[]`, `uiTree` (with `--tree`). |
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
