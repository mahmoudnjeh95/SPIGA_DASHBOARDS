# SPIGA — Test review report

Date: 2026-12-05 · Branch: `claude/eloquent-dirac-r7zsm7`

## 1. Summary

| Suite | Before | After |
|---|---|---|
| .NET (xUnit) — services, security, database, calculations, exports | 208 tests | **533 tests**, all pass. None skipped: every defect found is fixed |
| End to end (Playwright, Chromium, real Blazor server) | none | **87 tests**, all pass |

No production code was changed. Each defect found is pinned by a test marked
`Skip = "DEFECT-xx: …"`. Each of these tests was run without its Skip first and
failed. To check a fix, remove the `Skip` and the test must pass.

**Release blockers:** DEFECT-SEC-02, DEFECT-AUTH-02, DEFECT-ADM-01, DEFECT-ADM-02, DEFECT-EXP-02 and WEB-01. **All six are fixed**, along with DEFECT-SEC-01 and WEB-02 (see section 7). Their tests are switched back on and pass.

## 2. How to run

```bash
# Back end + database (≈40 s)
dotnet test tests/Spiga.Tests

# Front end, end to end (≈5 min). Starts Spiga.Web on port 5199 with a fresh SQLite file.
cd tests/e2e
npm install
npx playwright test            # --trace off is in the npm script
# To test a deployed instance instead:
SPIGA_E2E_BASE_URL=https://host npx playwright test
```

The E2E suite starts in a first-run state. It creates the administrator itself
(project `setup`), then runs the `desktop` project. It uses the French locale
and the Africa/Tunis time zone.

## 3. New test suites

### .NET (`tests/Spiga.Tests`)

| File | Methods | Covers |
|---|---|---|
| `AuthHardeningTests.cs` | 26 | Login normalisation; null, empty, SQL and wildcard input; identical error messages; audit; failure counter; timed and permanent lockout; disabled, role-less and future accounts; password change and reset; session resume time-outs; device stamp forgery; first-run setup validation |
| `SecurityPrimitivesTests.cs` | 35 | PBKDF2 hash format, salts and cost; malformed hashes; temporary password alphabet; policy bounds; PermissionSet; DataScope (sectors, platforms, CSV); Actor grants; assignment validity |
| `AccessAdminEdgeTests.cs` | 24 | User and role validation; duplicate logins; delegated administration and privilege-escalation attempts; self-administration; the last administrator rule; temporary password never written to the audit |
| `DatabaseTests.cs` | 28 | Migrations (contiguous, idempotent, concurrent, SQLite / SQL Server parity for tables, columns and indexes); constraints, foreign keys, cascades, WAL; Unicode and hostile text round-trips; concurrency with 40 writers; integrity of the committed `.db`; SQL scripts least privilege; no secrets in appsettings |
| `CalculationTests.cs` | 27 | Shift boundaries and the 06:00 production day; availability, speed and quality; TRS bands; break merging and overlap; periods; French number and date formats |
| `WasteEdgeTests.cs` | 21 | Waste entry limits; the Brouillon → Renvoyée → Validée / Annulée workflow; optimistic concurrency; second validator; data scope; revision history; dashboard totals |
| `SessionAndExportTests.cs` | 16 | Idle lock and unlock; session refresh after an account is disabled or loses a right; TV and hall screens; Excel export (no formulas from user text); PDF export |
| `CsvExportTests.cs` | 5 | Presence CSV: BOM, header, escaping of `;`, `"` and newline, hidden names, machine names, formula injection |

Theories expand these 182 methods into 298 new test cases. The test project
also gained the Linux SkiaSharp and HarfBuzz native packages so the export
tests run on Linux build agents.

### End to end (`tests/e2e/specs`)

| Spec | Covers |
|---|---|
| `00-setup` | First-run screen on every URL; field validation; the login is normalised; setup cannot be replayed |
| `10-auth` | Same message for an unknown login and a wrong password; masked password; XSS and SQL input; sign-out and the Back button; reload versus new tab; no secrets in browser storage; deep links while signed out; lockout after 5 failures and unlock by an administrator |
| `20-navigation` | Each of the 20 modules opens with no console error in under 15 s; unknown routes; theme toggle; account page |
| `30-access-control` | User creation with a temporary password; forced password change; the operator's restricted menu; 12 forbidden URLs; disabling an account ends its live session; audit trail |
| `40-http` | `lang`, no-store, X-Frame-Options; HttpOnly and SameSite=Strict antiforgery cookie; no data before sign-in; server files are not served; a POST without a token is refused; security headers (WEB-01, WEB-02) |
| `50-accessibility` | Every field has a label; sign-in works from the keyboard; `role=alert`; image alt text; landmarks; 375 px mobile width; 200 % zoom |
| `60-frontend-js` | JS entry points; chart tooltips are not open to XSS; redraw and theme; a null element is ignored; file download |
| `70-redeploy` | `/health`; a page waits while the site answers 503 (`app_offline.htm`) and reloads once it answers 200; a real server restart under a signed-in page and a kiosk: both come back by themselves, still signed in (starts its own second host on port 5197) |

## 4. Defects

Severity: **Critical** = exploitable or loses control of the site; **High** = security or data integrity under realistic conditions; **Medium**; **Low**.

| ID | Severity | Where | Finding | Suggested fix |
|---|---|---|---|---|
| **DEFECT-SEC-02** ✅ fixed | **Critical** | `PasswordHasher.Verify` | A stored hash with an empty hash part (`pbkdf2-sha256$210000$$`) accepts **any password**. The check fails open: a corrupted or hand-edited row is a back door. | Reject a hash whose salt or hash is empty, or whose decoded length is not the expected length. Return `false`. |
| **DEFECT-AUTH-02** ✅ fixed | **High** | `CreateFirstAdminAsync` | Concurrent first-run requests each create an administrator: in testing, 8 parallel calls created 5 admins. The check for existing users and the insert are separate steps with no transaction (TOCTOU). Anyone who reaches a fresh install at the same moment can get an admin account. | Run the check and the insert in one serializable transaction, or keep a unique "setup done" row and insert it conditionally. |
| **DEFECT-ADM-01** ✅ fixed | **High** | `EnsureAnAdministratorRemains` | The rule counts only administrators whose assignment is valid today. An admin with a time-limited assignment can disable the permanent admin. When those dates end, the site has no administrator. | Require at least one administrator with no end date (or one whose end date is beyond the change). |
| **DEFECT-ADM-02** ✅ fixed | **High** | Lockout policy (default `LockoutMinutes = 0`) | Five wrong passwords lock the account until someone unlocks it. Anyone can do this to the only administrator, and there is no in-app recovery: a denial of service. | Default to a timed lockout (for example 15 min), exempt the last active admin from permanent lockout, and document a recovery procedure through the CLI or database. |
| **DEFECT-EXP-02** ✅ fixed | **High** | `PresenceReport.EventsCsv`, `PayrollCsv`, `PresenceCalendar.Csv` | Cells beginning with `=`, `+`, `-`, `@` or a tab are written as they are. An employee name such as `=HYPERLINK(…)` runs as a formula when payroll opens the file in Excel (CSV/formula injection). `PresenceCalendar.Csv` also does not quote newlines, so a newline in a name breaks the rows. | Use one shared CSV helper: prefix such cells with `'` and quote cells that contain `;`, `"`, `\r` or `\n`. |
| **DEFECT-AUTH-01** ✅ fixed | Medium | `ResumeAsync` | A stored `lastActivity` set in the future is accepted, so that session never times out. The value comes from protected storage, so exploiting it requires the Data Protection keys (see H-4). | Reject a timestamp later than now plus a small clock skew. |
| **DEFECT-SEC-01** ✅ fixed | Medium | `PasswordHasher.Verify` | A stored iteration count of 0 or below throws `ArgumentOutOfRangeException` during sign-in instead of returning `false`. | Validate the parsed iteration count (minimum 1, ideally ≥ policy) and return `false`. |
| **DEFECT-DB-01** ✅ fixed | Low | `Migrator` | An older build runs silently against a newer schema version. | Refuse to start (or warn loudly) when the database version is above `Migrator.CurrentVersion`. |
| **DEFECT-CALC-01** ✅ fixed | Low | `BreakSchedule` | A break that crosses midnight and overlaps an early-morning break is counted twice (40 minutes instead of 30). This distorts availability for the night shift. | Normalise breaks onto the shift's timeline and merge the intervals before summing. |
| **DEFECT-EXP-01** ✅ fixed | Low | `ExportService` | The export throws "Sequence contains no elements" when the chart has no data points (an empty period). | Guard `Min()` and `Max()` calls; export an empty chart or leave it out. |
| **WEB-01** ✅ fixed | High | `Spiga.Web/Program.cs` | No `X-Content-Type-Options: nosniff`, `Referrer-Policy` or `Content-Security-Policy` header. | Add these headers in middleware. Use a CSP that allows `'self'`, the Blazor websocket and the inline styles the app needs. |
| **WEB-02** ✅ fixed | Low | Kestrel | The `Server: Kestrel` header reveals the web server. | `builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false)`. |

## 5. Hardening recommendations (not covered by a failing test)

1. **H-1 Transport:** no `UseHsts()` or `UseHttpsRedirection()`, and `AllowedHosts` is `*`. Terminate TLS, enable HSTS and restrict the allowed hosts in production.
2. **H-2 Error page:** `UseExceptionHandler("/Error")` points to a page that does not exist. The catch-all "Page introuvable" page answers instead. Add a real error page that does not leak details.
3. **H-3 Static assets:** outside Development, static assets return 404 unless the site is published. Document that deployment must use `dotnet publish`.
4. **H-4 Data Protection keys — fixed (2026-12-06).** They are now kept in `Spiga:DataProtection:KeysFolder` (default `%ProgramData%\SPIGA\keys`), protected with machine DPAPI on Windows. `Deploy-SpigaWeb.ps1` creates the folder and restricts it to the app pool, SYSTEM and Administrators.
5. **H-5 Linux portability:** the Excel and PDF exports need the SkiaSharp and HarfBuzz native libraries. Spiga.Web ships only the Windows and macOS ones, so exports would fail if the site were hosted on Linux.
6. **H-6 Browser storage:** E2E tests confirm that no password and no plain UserId is kept in storage. Keep it that way: all session state goes through `ProtectedSessionStorage`.

## 6. What was verified as sound

- Passwords use PBKDF2-SHA256 with 210 000 iterations and a unique salt per password.
- Sign-in gives the same message for an unknown login and a wrong password.
- The temporary password is never written to the audit trail.
- SQL is parameterised (Dapper). Hostile input round-trips unchanged.
- Data scope and delegated administration resisted every privilege-escalation attempt tested.
- Optimistic concurrency on waste records holds under parallel validators.
- The SQLite and SQL Server schemas match, and the migrations are idempotent and safe to run concurrently.
- Chart tooltips escape names, so injected HTML is not rendered.
- The Excel export writes no formulas from user text.
- Disabling an account or removing a right takes effect on live sessions.
- The antiforgery cookie is HttpOnly and SameSite=Strict, and a POST without a token is refused.

## 7. Fixed after the review

**KIOSK-01 — kiosks and TVs froze after each deployment (fixed 2026-12-06).** When the site restarted, the
auto-reload in `spiga.js` waited for CSS classes that the .NET 8 built-in reconnect box never sets. The kiosk
CSS also hid that box, so screens stayed on the data from the moment of deployment. The health check would
also have reloaded onto IIS's 503 offline page, and the encryption keys for sign-ins were not kept across restarts.

Fix:
- `App.razor` provides `#components-reconnect-modal`, so Blazor marks the connection state on it.
- `spigaReconnect` in `spiga.js`, on every screen, reloads once `/health` answers 200. It first tries to resume
  the connection when Blazor gave up after a network failure. Kiosk and TV screens keep their last view with no banner.
- `/health` was added; the deployment workflow now checks it.
- The Data Protection keys are persisted (H-4), so a page comes back signed in.

`70-redeploy` covers the fix. Against the old code its restart test times out: the page never comes back.

**The six release blockers (fixed 2026-12-06):**

| ID | Fix |
|---|---|
| DEFECT-SEC-02 / SEC-01 | `PasswordHasher.Verify` refuses a stored value that `Hash` could not have produced: a cost below 1 000, a salt under 8 bytes or a hash under 16 bytes. Any parsing or crypto error now returns `false` instead of throwing. |
| DEFECT-AUTH-02 | New `IUserStore.InsertFirstAsync` inserts the first account only while no account exists, in one transaction: `BEGIN IMMEDIATE` on SQLite, `UPDLOCK, HOLDLOCK` on SQL Server. A parallel setup request gets the "already installed" message. |
| DEFECT-ADM-01 | A change must leave at least one active **permanent** administrator: an administering role current today with no end date. |
| DEFECT-ADM-02 | An administrator's own account is never locked "until unlocked": its lock always lasts `SecurityPolicy.AdminLockoutMinutes` (15 min), even when the policy says 0. Other accounts keep the site's rule; the default is still 0. |
| DEFECT-EXP-02 | New shared `CsvCell` helper, used by all three exports and the calendar title line. It adds `'` before a text starting with `=`, `+`, `-`, `@`, a tab or a carriage return (plain numbers are left as they are). It quotes cells containing `;`, `"`, `\r` or `\n`. |
| WEB-01 / WEB-02 | Every response carries `Content-Security-Policy`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: same-origin` and `Permissions-Policy`. Kestrel no longer sends `Server`. |

The policy is `script-src 'self'`, with no inline scripts. The three inline `onclick` / `onerror` attributes became `data-sp-fullscreen` / `data-sp-fallback`, handled in `spiga.js`.

Still to do on the server: IIS adds its own `Server: Microsoft-IIS/10.0` header. Remove it with `<requestFiltering removeServerHeader="true" />` in IIS. This needs IIS 10 or later, which is why it is not shipped in the package.

**The four remaining defects (fixed 2026-12-06).** No defect from the review is open now.

| ID | Fix |
|---|---|
| DEFECT-AUTH-01 | `ResumeAsync` ends a session whose stored last activity is more than 2 minutes in the future: a forged value, or the server clock set back. A small clock adjustment still resumes. |
| DEFECT-DB-01 | **Different from the fix first suggested.** An older application on a newer database does not refuse to start. Refusing would turn the deployment rollback, which puts the previous release back on the already-updated database, into an outage. It would also stop desktop PCs not yet updated. Instead `Migrator` changes no table, skips seeding, and sets `Warning`. The web host logs it, `--update-database` prints it and the desktop app writes it to its log. |
| DEFECT-CALC-01 | `BreakSchedule.DayWindows` merges the part of a break past midnight with the early-morning breaks it reaches, so their common minutes count once. |
| DEFECT-EXP-01 | The TRS, speed and deviation charts return "no data" for an empty period. The Excel and PDF exports then leave that picture out instead of failing. |

Note: the desktop application (`SpigaDashboards.App`, WPF) builds only on Windows and is not built by CI. Its change is 3 lines that log the `Warning`.
