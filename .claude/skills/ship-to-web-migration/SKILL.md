---
name: ship-to-web-migration
description: The only allowed way to get a change into the web-migration branch, which auto-deploys Spiga.Web to the IIS site on SRV-WEIGHTCTRL. Use BEFORE any commit, push, merge or deploy in this repo, and whenever asked to commit, push, "ship", "deploy", "put live", "release" or "update the site". Covers the feature-branch -> pull request -> merge flow, what the merge triggers, how to check the deploy, and how to roll back.
---

# Shipping a change: feature branch -> pull request -> merge

`web-migration` is the **deploy branch**. A merge into it deploys Spiga.Web to
the live site http://192.168.2.251/ (IIS site `SpigaWeb`, `C:\inetpub\SpigaWeb`).
The branch is protected by a ruleset: direct pushes are **rejected**
("Changes must be made through a pull request"), and the `Build & test`
check must pass before a merge.

**Never** commit on `web-migration` and push it, force-push it, or try to
get around the ruleset. Always use this flow:

## 1. Start from an up-to-date web-migration

```powershell
git checkout web-migration; git pull
git checkout -b feature/<short-name>      # e.g. feature/polyvalence-export, fix/login-timeout
```

If there are already uncommitted changes on `web-migration`, create the
feature branch first (`git checkout -b feature/<short-name>`): the changes
come along, nothing is lost.

## 2. Work and commit on the feature branch

Commit as usual. This server has no global git identity: commit with the
repo's existing author for that command only, never change the git config:

```bash
git -c user.name="$(git log -1 --format=%an web-migration)" -c user.email="$(git log -1 --format=%ae web-migration)" commit -m "..."
```

Before pushing, run the tests the pipeline runs:

```powershell
& "C:\Program Files\dotnet\dotnet.exe" test tests/Spiga.Tests/Spiga.Tests.csproj -c Release --nologo
```

## 3. Push the feature branch

```powershell
git push -u origin feature/<short-name>
```

Pushing a feature branch deploys nothing.

## 4. Open the pull request into web-migration

The `gh` CLI is not installed here, so give the user the link to open it:

`https://github.com/mahmoudnjeh95/SPIGA_DASHBOARDS/compare/web-migration...feature/<short-name>`

The **base must be `web-migration`** (not `main`). `Build & test` then runs on
a GitHub-hosted Windows machine (~5 min).

## 5. Merge = deploy

Only the user merges, and only once `Build & test` is green. Never merge for them.
The merge starts **Deploy to IIS** on the self-hosted runner on this server
(service `actions.runner.mahmoudnjeh95-SPIGA_DASHBOARDS.SRV-WEIGHTCTRL`), which runs
`deploy/Deploy-SpigaWeb.ps1`. It backs up the live site, takes it offline
(app_offline.htm), copies the files, runs `--update-database`, brings it back
and checks `http://localhost/`. On failure it restores the previous release.
The site is unavailable for about a minute: tell the user before they merge.

Watch: https://github.com/mahmoudnjeh95/SPIGA_DASHBOARDS/actions

## 6. Check the deploy on the server

```powershell
Get-Content C:\inetpub\SpigaWeb\version.txt          # commit= should be the merge commit
Get-ChildItem C:\inetpub\SpigaWeb-releases -Directory  # backups, last 5 kept
```

Afterwards, clean up locally:
`git checkout web-migration; git pull; git branch -d feature/<short-name>`

## Rollback

- Preferred: revert the change on a new branch and go through steps 2-5 again.
- Emergency, without GitHub (elevated PowerShell on the server):
  ```powershell
  .\deploy\Deploy-SpigaWeb.ps1 -PackagePath C:\inetpub\SpigaWeb-releases\<timestamp> `
      -SitePath C:\inetpub\SpigaWeb -AppPool SpigaWeb -HealthUrl http://localhost/
  ```

## Never touch

- `C:\inetpub\SpigaWeb\appsettings.Production.json` (holds the stats DB password; server-only, never in git) and `C:\inetpub\SpigaWeb\logs\`.
- The IIS site and its bindings (in applicationHost.config). The site is HTTP only, on purpose (no certificate to install on the users' PCs): do not add an HTTPS redirect or rewrite rules in web.config.

## If a deploy fails

- Deploy job stays "Waiting for a runner": check the runner service is
  Running (`Get-Service actions.runner.*`) and its log in `C:\actions-runner\_diag`.
- Otherwise read the failing step's log on the Actions page; the previous
  release is already back in place.
