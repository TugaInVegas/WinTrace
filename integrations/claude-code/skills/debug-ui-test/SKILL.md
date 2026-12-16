---
name: debug-ui-test
description: Find out why a Windows desktop UI test (WinAppDriver or NovaWindowsDriver) failed, using its WinTrace trace. Use when a desktop UI test failed, when trace files (*_failed.zip / *_failed.md) exist in the project's trace folder, or when asked to fix a failing desktop test.
---

# Debug a failed desktop UI test with WinTrace

Work from the evidence in the trace before changing code. Do not re-run long UI tests just to look at them.

## 1. Find the trace

- Traces of failed tests are `<test>_<yyyyMMdd_HHmmss>_failed.zip`, with a `.html` viewer, a `.md` report and the
  screenshot at the failure (`.png` or `.jpg`) next to them. Every command also reads the `.html` when the zip was
  not kept (for example a CI artifact). Default folder: `TestResults/WinTrace` under the test output
  (`bin/<Configuration>/<TargetFramework>/`); the project may configure another folder (look for `TraceSession`).
- List them, newest first: `wintrace list <folder> --failed` (add `--json` for structured output).
- If `wintrace` is missing: `dotnet tool install -g WinTrace.Cli`.
- No trace because the run crashed, timed out or was stopped? `wintrace recover <folder>` writes `*_aborted.zip`
  from the live copy in `<folder>/.live/`; the step that was running is marked *Unfinished*.

After a full run with several failures, start with the run report: `wintrace report <folder> --history <archive>`.
It groups failures by cause and marks each one new, recurring or intermittent; work on one cause at a time.

## 2. Read the failure

1. Run `wintrace diagnose <zip or folder>` first. It gives the cause code, the fix (for a mistyped locator: the
   value to replace and the file and line), the error and only the UI that matters (refs like `e15`), in a few
   hundred tokens. When its confidence is `high`, act on it without reading further.
2. Otherwise, or to confirm: open the code at `Code:`, look at the failure screenshot (the image file named like the
   trace), and read the `.md` next to the trace (the same diagnosis on top, then the steps that led to the failure).
3. For more: `wintrace inspect <zip or folder>`; `--tree` prints the whole UI tree, `--extract <dir> --all` saves every
   step's screenshots, `--step <n>` shows another step, `--json` gives structured output.

## 3. Decide the cause

`diagnose` cause codes:

| Cause | What it means | Usual fix |
|---|---|---|
| `locator-typo` | No element matches; one is a close match (typo or renamed AutomationId/Name). | Apply `locatorFix`: replace `oldValue` with `newValue` at `callSite`; check with `snapshot --verify`. |
| `element-ambiguous` | The locator matches several elements; the lookup may have taken another. | Use the unique locator given, or scope to the container. |
| `timing` | The element was there when the failure was captured: it appeared after the lookup gave up. | An explicit wait for it, not a longer sleep. |
| `element-disabled` / `element-offscreen` / `element-not-interactable` | Found, but disabled, off screen, or covered. | Wait for it to be enabled / scroll it into view / close what covers it. |
| `other-window` | Not in the window the driver searched; the app had another window open. | Handle or switch to that window (dialog, popup). |
| `no-effect` | Never appeared, and the step before did not change the screen. | Fix that earlier step (wait before clicking, or click something else). |
| `element-missing` | Nothing in the UI is or resembles it. | Look at the screenshot: another page or tab, or a step that did not run. |
| `app-busy` / `app-crashed` | The app was not responding or busy / had exited. | Wait for the app / look for a crash; not a locator problem. |
| `driver-lost` | The WinAppDriver/Appium session was gone. | Check the driver and teardown; not a locator problem. |
| `environment` | Locked or non-interactive desktop. | Fix the machine; not the test. |
| `assertion` | Every step passed; a check after them failed. | Compare the expected value with the last screenshot. |
| `stale-element` | The element was rebuilt after it was found. | Find it again right before using it. |
| `web-step` | A Playwright step failed. | Read the error and browser lines; open the Playwright trace for DOM and network. |
| `no-locator` / `step-error` / `aborted` | No locator recorded / another exception / the run stopped. | Read the error and the code at `location`. |

When the diagnosis is `low` confidence or `unknown`, use the evidence:

| Evidence | Likely cause | Fix |
|---|---|---|
| Similar element with a high score (≥ 80%) | Typo or renamed AutomationId/Name | Use the suggested locator. If it says "matches N elements", scope it to a parent instead. |
| No similar element, UI tree present | Element not there yet, or in another window/dialog | Add an explicit wait for it; attach to the right window. |
| "Test failed outside the recorded steps" | Assertion or code outside any step | Read the failure message; the screenshot shows the state before it. |
| `failed in nested step #N` | The failure happened inside a nested step | Read step #N: its error, stack trace and capture. |
| No screenshots or UI tree | Driver session was gone | Check the previous step and whether the app crashed. |
| `Observed: app not responding` / high app CPU | App was busy | Wait for the app to be ready; keep the locator. |
| Previous step left the screen unchanged | That action did not take effect | Wait before it, or wait for its effect. |
| "Other windows of the app" lists a popup | The element is in that popup window | Look for it there. |
| `missed (recovered)` steps | Probes that threw and were handled | Not the failure; ignore. |
| Run report: first difference from the last passing run | Where this run went another way | Start there, not at the final error. |
| Environment warning: lock screen / non-interactive / Remote Desktop | The machine, not the test | Report it; do not change test code for it. |
| `intermittent` in the run report | Flaky test or environment | Compare with the earlier failures' traces before changing waits. |
| Recovered errors in a passed test | Expected misses (probes, optional dialogs) | Usually nothing to fix. |
| `[web]` step failed, or `console.error` / `HTTP 5xx` lines just before the failure | The web part (Playwright) failed or left bad state | Read the web step's call log and the browser lines; for DOM details open the Playwright trace from `playwright/` in the zip with `playwright.ps1 show-trace`. |

Check a locator against the live app when it is running: `wintrace snapshot --window "<window title>" --find "<text>"`,
and measure a fix with `--verify accessibilityid=<id>` (match count, native vs XPath time).

## 4. Fix and report

- Change the smallest thing that addresses the cause (locator, wait, window switch). Prefer
  `MobileBy.AccessibilityId` locators; XPath is slow on WinAppDriver.
- Do not hide failures: no catch-and-ignore, no longer blanket sleeps, no retries added just to pass.
- In your summary, name the trace you used, the step that failed, the evidence (similar element, screenshot) and
  the change. If the UI tests cannot be run here, say so and give the exact command to verify.
