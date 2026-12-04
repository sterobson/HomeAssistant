# Deployment

Deployment is handled by a **separate, shared tool** that lives outside this repo:

```
C:\Users\stero\source\repos\Deployment\
```

It discovers this repo by finding `.deployment/deploy-config.json`, and deploys all
three parts of the system. It is menu-driven — there are no command-line flags for
picking an environment or task.

```powershell
pwsh C:\Users\stero\source\repos\Deployment\deploy.ps1
```

From the menu: pick the project, pick **Deploy**, pick the environment, pick tasks.
The same tool also launches the local dev stack and manages secrets and environment
variables. Its own `README.md` is the reference for the tool itself; this file covers
what is specific to HomeAssistant.

> **The legacy script.** `deploy.ps1` in this repo's root is the superseded 3,500-line
> red/green script. It still runs, but it reads secrets from `~/.homeassistant-deploy/`
> and state from `.deployment/state.json`, which the current tool does not use. Prefer
> the Deployment repo. The root script is kept only until the slot-swap behaviour is
> reimplemented there.

## Environments and tasks

Defined in `.deployment/deploy-config.json`.

### `production` — resource group `HomeAssistant-Production-RG`

| Task | Type | Target |
|---|---|---|
| `backend` | `azure-functions` | Slot `homeassistant-prod-functions` |
| `frontend` | `azure-static-web-app` | `delightful-plant-0656dfa03.4.azurestaticapps.net`, served at `https://homeassistant.everymilesoftware.com` |
| `hardware` | `dotnet-publish` | Copied to `\\192.168.1.188\config\netdaemon6` (the Samba share add-on, **by IP**), with the NetDaemon add-on stopped around the copy (`preCopyCommands`/`postCopyCommands`, since 2026-12-04; see "Why a website update did nothing" below), and uploaded to `/api/app-release/upload` for OTA |

The frontend build receives `VITE_API_URL` (templated from the backend task's URL) and
`VITE_FUNCTION_KEY` (from the stored secret). The hardware task runs `nd-codegen` as a
pre-build step and runs `Backend/Tests` before publishing.

### `local`

Runs the whole stack on this machine: Functions on **7159**, frontend dev server on
**5173**, the NetDaemon app via `dotnet run`, and Azurite for storage
(blob **10030**, queue **10031**, table **10032**, data in `.azurite`).

Note the frontend port here differs from `Frontend/vite.config.js`, which defaults Vite
to **3000** when you run `npm run dev` yourself.

### `testing`

`.deployment/state.json` still carries a `testing` environment pointing at the
`sterobson-homeassistant-testing` slot, but there are no `testing` tasks in
`deploy-config.json`. Treat testing as retired unless you re-add it.

## Config and secrets are not in git

`.gitignore` excludes the whole `/.deployment` directory, so **`deploy-config.json` and
`state.json` exist only on the machine that last deployed.** There is no copy in the
repository and no backup. If you set up a new machine you will have to recreate the
config by hand.

Secrets are DPAPI-encrypted per user, keyed by the project GUID from `deploy-config.json`:

```
~\.deploy-secrets\b7e3a1d9-4c2f-48a6-9e1b-5d8f0c3a7e42\secrets.json
```

Being DPAPI, they are tied to this Windows user on this machine and cannot be copied to
another. Use the tool's **Manage secret keys** menu rather than editing the file.

## Web push (VAPID keys)

Push notifications (built 2026-12-02, not yet deployed) need four Function app settings: `VapidPublicKey`,
`VapidPrivateKey`, `VapidSubject` and `PushSendKey` (the master secret each house's send key is derived from). The owner makes
and sets them, on the Function app only; nothing in the repo holds a real value, and no Home Assistant host needs a file.

**Done through the Deployment tool (2026-12-02).** All four were generated on the owner's PC straight into the Deployment
tool's DPAPI secrets store (`~\.deploy-secrets\<projectId>`, keys `production:VapidPublicKey` etc.), never printed, and
added to the production backend task's `requiredEnvVars` in `.deployment/deploy-config.json`. The tool's next deploy
of the Functions app sees them missing on Azure and sets them from the store (its table shows only the first characters).
`VapidSubject` is the site's `https://` address, so no email address goes to the push services. The steps below are the
manual way, for another machine or a re-key; **never re-key `VapidPublicKey` casually** (step 3). The values are only in
that store (encrypted to the owner's Windows account): put them in a password manager too if they must survive this PC.

1. Make a key pair once, anywhere with Node (nothing is installed by this):
   ```powershell
   npx web-push generate-vapid-keys --json
   ```
   It prints a `publicKey` and a `privateKey`. Keep the private key like any secret (password manager); never commit it.
2. Set them on `homeassistant-prod-functions`, with a contact the push services can use (`mailto:` an address you read, or an
   `https:` URL):
   ```powershell
   az functionapp config appsettings set -g HomeAssistant-Production-RG -n homeassistant-prod-functions --settings "VapidPublicKey=<publicKey>" "VapidPrivateKey=<privateKey>" "VapidSubject=mailto:<your address>"
   ```
   The app restarts when settings change. `GET /api/push-config` should then answer `{"configured":true,"publicKey":"…"}`.
3. **Never change the public key afterwards without expecting every device to need re-enabling**: a browser's
   subscription is tied to the key it was made with.
4. Make the **master send key** (`PushSendKey`). Each house's own key (the one `push-send` requires in header
   `X-Push-Send-Key`) is derived from it and the house ID, and the Functions app delivers it to that house's app, so a key
   from one house cannot push to another. 32 or more random bytes; for example in PowerShell (it prints the key once: copy it straight
   into your password manager and the two places below, and do not paste it into the repo, a ticket or a chat):
   ```powershell
   [Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Maximum 256 }))
   ```
   (`Get-Random` is not a cryptographic generator: for a key you would rather not doubt, use
   `[Convert]::ToBase64String([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(32))` instead.) Set it **only on
   the Function app**, with the same `az functionapp config appsettings set` as step 2 and `"PushSendKey=<key>"`. **Nothing goes
   on any Home Assistant host**: no `Push:SendKey` in `appsettings.secrets.all.json`, for you or for anyone else. Each house's
   app asks the Function app for its own key (encrypted to the app's public key) at start-up, when told, and every 30
   minutes. If a host still has the old shared key in `Push:SendKey` **remove it**: that setting still wins over the delivered
   key, but the old key is no longer accepted, so the app logs `The Functions app refused the push send key (401): Push:SendKey ...
   is not this house's key` and the status page's "Push notifications" row stays amber or green on a key that does not work.
   (`Push:SendKey` is still honoured as an override, but then it must be that house's derived key, which is not something to type.)

   Until the Function app has `PushSendKey`, `push-send` answers 503 `push-send-key-not-configured` (it fails closed, never
   open) and `push-key` answers 404; a house's app then reports `pushKeySource: none` (amber "No push send key" on the status
   page) and picks its key up within 30 minutes of the setting being set. Another house's key or the master key in the header
   gets 401 `invalid push send key`. The app-offline timer (below) sends from inside the Function app and needs no key. To
   rotate the master, change it on the Function app only: every house's key changes with it, and each app fetches the new one
   on its next failed send (401) or within 30 minutes.

   **What this does not protect:** anyone who has a house ID can register a public key for it and obtain that house's key
   from `push-key`, exactly as they could with the Axle token. It stops one house's key reaching another, not a holder of the
   house ID.

Order: deploy **Functions first** (it links the shared notification DTOs and has the push endpoints and the app-offline timer
`AppOfflineCheck`, which runs from the next 01:30, 07:30, 13:30 or 19:30 UTC and needs only the VAPID settings, not the send
key; it also has `push-key` and the `push-key-changed` announcement; the NetDaemon app has no key, so sends nothing, until
steps 2 and 4 are done), then the NetDaemon app (which fetches its key by itself), then the frontend (the "Push notifications"
row on the status page). Then, on each phone: open the installed web app → menu → Notifications → Enable on this device →
Send test notification. On iPhone and iPad the web app must be installed to the Home Screen first (iOS 16.4 or later);
in a plain Safari tab the Enable button stays off.

## Verifying what is actually deployed

Git history will not tell you — pushed is not deployed. Ask the running app:

```bash
curl -s https://homeassistant-prod-functions.azurewebsites.net/api/version
```

The response is the `DeploymentVersion` baked into the assembly at build time via
`/p:DeploymentVersion=<timestamp>-<sha>`, so the trailing SHA identifies the deployed
commit exactly. `GET /api/health` is a cheap liveness check. Both are anonymous.

The NetDaemon app versions itself differently: the `GenerateVersionFile` MSBuild target
writes `version.txt` (`yyyyMMddHHmmss` UTC) into the publish directory on every publish,
and the OTA endpoints under `/api/app-release/` compare running against desired.

## GitHub Actions

`.github/workflows/` holds two workflows that build the frontend and push to GitHub
Pages — `deploy-github-pages.yml` (on `development` or `testing`) and
`deploy-release.yml` (on `release`).

**Both are effectively dead.** The `development` and `release` branches do not exist, and
production has moved to Azure Static Web Apps. `Frontend/vite.config.js` still contains
the GitHub Pages base-path logic (`GITHUB_PAGES`, `DEPLOY_PATH`) these workflows rely on.
Delete all three together, or leave them all alone — don't half-remove it.

## Deploying by hand, and what the tool does not do

The tool is a menu-driven script with many `Read-Host` branches (environment-variable sync, git
commit and push, token entry, a Stripe step). Piping answers into it is unsafe: a line meant for a menu
can be swallowed as an app setting value and written to production. The 2026-10-17 deploy instead ran
each step as an explicit command, using the tool's own modules only to resolve the DPAPI secrets
in-process (`Resolve-TemplateValue` from `modules\ConfigManagement.ps1`, never printed). The steps,
in the order that works:

1. **Preflight and backup.** Clean `main`, in step with `origin/main`. Save production's `schedules`,
   `device-settings`, `battery-rules`, `house-details` and `heating-config` blobs (anonymous GETs for
   house `1234567`) before changing anything.
2. **Functions.** `func azure functionapp publish homeassistant-prod-functions --dotnet-isolated
   --dotnet-cli-params "/p:DeploymentVersion=<yyyy.MM.dd.HH.mm>-<sha>"` from `Backend\HomeAssistant.Functions`.
   Backward compatible with the running app, so it goes first. Then read `/api/version` back. The tool
   also writes a `DEPLOYMENT_VERSION` app setting; nothing reads it (the version is baked into the
   assembly), so skipping it avoids a production settings write.
3. **NetDaemon app.** `dotnet test`, then `dotnet publish Backend/App -c Release --self-contained false
   -p:DebugType=none -p:DebugSymbols=false -o publish\hardware-app`. Copy everything **except
   `appsettings.*.json`** to the share (the real `appsettings.secrets.all.json` and
   `appsettings.production.json` live only on the host and must never be overwritten; the Axle VPP token, `Axle.Token`,
   goes in `appsettings.secrets.all.json` there, since 2026-12-01), verify
   `HomeAssistant.dll` byte-for-byte, upload the OTA zip, then **restart the NetDaemon add-on yourself**:
   the tool does not, and the running app keeps the old code in memory until it restarts. Confirm via
   `GET /api/app-release/running?houseId=1234567` reporting the new `version.txt`.
4. **Data migration, if the release changes room names.** The app matches room names in code, so the new
   app on old names (or the reverse) leaves those rooms unbound until the blob is migrated. Do it straight
   after the app restarts, with `LocalEnv/migrate-rooms.mjs` (or `LocalEnv/add-room.mjs` to add one new room; dry run first; writing to production needs
   `--apply --i-mean-production`). The live app picks up the change over SignalR within seconds.
5. **Frontend.** Build with `VITE_API_URL` and `VITE_FUNCTION_KEY`, then `swa deploy` with the token from
   `az staticwebapp secrets list`. Compare the live `index-*.js` name to the local build to prove it.

`nd-codegen` (the tool's pre-build step) was skipped: it regenerates `HomeAssistantGenerated.cs` from the
live Home Assistant, which makes the deployed build differ from the commit.

The 2026-10-19 deploy (`d3ff40a`) followed the same steps and added these, all checked by hand:

- **Restarting the add-on:** `node tools/ha/addon.cjs c6a2317c_netdaemon6 restart`. The app reported its new
  `version.txt` to `/api/app-release/running` within about 30 seconds.
- **Uploading the OTA zip does not trigger an update.** `app-release/upload` only stores the release; the app
  updates itself only when a desired version is set (`app-release/desired`, from the settings menu).
- **The publish output has an `apps/` subfolder** (`YamlConfigApp.yaml`). The tool's copy step copies top-level
  items without `-Recurse`, so it never updates that folder. Copy with `-Recurse` and still skip
  `appsettings.*.json`. The publish output contains no `appsettings.*.json` at all as of this release, but keep
  the exclusion.
- **`frontend.staticWebAppName` in the config holds the default hostname, not the resource name.** The resource is
  `HomeAssistant-Prod-WebApp` in `HomeAssistant-Production-RG`, which is what `az staticwebapp secrets list` needs.
- **`Frontend/.env.local` is read by production builds too.** It holds the local stack's `VITE_LOCALHOST_KEY` and
  API URL. Environment variables beat `.env` files in Vite, so the build sets `VITE_API_URL` and
  `VITE_FUNCTION_KEY` from the config and blanks `VITE_LOCALHOST_KEY`. Then it checks the bundle contains the
  production URL and no `localhost:7159` / `localhost:7071` before running `swa deploy`.
- **Straight after a restart the room states show every target as null** with `activeScheduleTrackId` 0. That is
  the app's first upload, sent before its first evaluation. Until the fix in the commit after `a2ffab2`, the
  evaluated targets then stayed off the API until some room's temperature or heating changed: a new target or
  track never triggered an upload. That took 2 to 7½ minutes after the four restarts on 2026-10-19, and looked
  like a slow start, but the add-on log showed the startup evaluation running within 5 s. With the fix the
  targets arrive with that first evaluation. `EvaluateAllSchedules` also now logs any failure ("Heating
  evaluation failed") instead of losing it, so the add-on log (Settings → Add-ons → NetDaemon → Log, not
  readable through the API) is where to look when targets do not appear.

The 2026-10-20 deploys (`659216c`-era fix, then `d60474c`) added these:

- **Run `func azure functionapp publish ... --dotnet-cli-params "/p:DeploymentVersion=..."` from PowerShell, not Git Bash.** Git Bash
  rewrites `/p:...` as a path, and the publish fails with `MSB1009: Project file does not exist`.
- **`Resolve-TemplateValue` needs three modules dot-sourced, not one:** `Output.ps1`, `SecretsManagement.ps1` and `ConfigManagement.ps1`
  (it calls `Get-StoredSecrets`). With only `ConfigManagement.ps1` it fails with "The term 'Get-StoredSecrets' is not recognized".
- **The OTA zip is built from the publish folder and uploaded to `app-release/upload?version=<version.txt>` with the `x-functions-key` header.**
  The publish folder can be anywhere (a scratch folder worked); only `version.txt` and the zip contents matter.
- **Adding one room needs `LocalEnv/add-room.mjs`** after the app that knows its name is live (see CLAUDE.md → hallway).

The 2026-10-21 deploy (`b3143ba`: heater warm-up, boiler history, occupancy on tracks) followed the same steps,
each as an explicit command, and added these:

- **`local.settings.json` is not production's storage.** Its `ScheduleStorageConnectionString` names
  `personalprojectsa4ee`; the production Functions app's own setting names `homeassistantprodstorage`. A data fix
  written with the local string lands where production never looks (the first boiler-history backfill did; its 38
  stray rows, and the `boilerhistory` table they were in, were deleted from `personalprojectsa4ee` the same day). Read the connection string from the app instead:
  `az functionapp config appsettings list --name homeassistant-prod-functions --resource-group HomeAssistant-Production-RG`.
- **The publish output now includes `appsettings.json`** (the base config, identical to the copy already on the share
  by hash). It is not one of the host's own `appsettings.*.json` files, so the usual exclusion leaves it in.
- The OTA upload and the frontend build were run as scripts that dot-source the three modules, resolve
  `${secret:function-key}` and `${backend.url}` in-process, and never print the key; the frontend script refuses to
  deploy a bundle without the production API URL or with a localhost one.

The late 2026-10-21 NetDaemon-only deploy (`a109baa`, version `20261021213714`: every HA command retried on error, fingerbot
presses confirmed, the turn-off check catching a radiator that never stops climbing) added these:

- **A restart drops the boiler verification in progress.** It lives only in the running app's memory. Before restarting
  with the boiler and the app's belief out of step, either let the check correct it first or realign them while the
  add-on is down (`tools/ha/realign-boiler.cjs --apply`, which also did this restart).
- Only the NetDaemon app changed, so the Functions app and the frontend were not redeployed. The copy and OTA upload
  were one script (the steps above, as before); the auto mode permission classifier refused it twice as a production
  deploy, and it ran once auto mode was switched off.

The 2026-10-22 06:13 BST NetDaemon-only deploy (`ce3f906`, version `20261022051117`: retries that really wait for HA,
the turn-on check that never gives up, den TV at 100 W) was the same script and an `addon.cjs ... restart`. Restarted
with the boiler confirmed off by the owner and the app believing off, so the turn-off check of the 06:09 press it
dropped had nothing to catch.

The 2026-10-22 06:38 BST deploy (`e4c3abd`, version `20261022053609`: the den TV latch) found this:

- **Copying over a running app can crash it.** About 20 s after the copy finished, the still-running old app died
  with `BadImageFormatException: Format of the executable (.exe) or library (.dll) is invalid` / `Index not found`:
  the runtime reads method metadata from the DLL files lazily, and they had been replaced underneath it. The restart
  that followed a few seconds later hid it; the 2026-10-21 copies sat 20+ minutes before their restart. **Stop the
  add-on before copying and start it afterwards** (`supervisor/api` `/addons/c6a2317c_netdaemon6/stop` and `/start`,
  as `tools/ha/realign-boiler.cjs` does), and check the boiler belief first: a stop drops any verification in progress.

Two more NetDaemon deploys followed on 2026-10-22, both done the safe way (`addon.cjs c6a2317c_netdaemon6 stop`, copy
and OTA upload, `addon.cjs ... start`), each with the owner confirming the boiler matched the app's belief first:
06:48 (`b135f06`, warm radiators in the turn-on check) and 06:58 (`41db0dd`, version `20261022055140`, the den TV latch
replaying its last 10 minutes at startup). The 06:48 one showed why the replay was needed: it came up during a dark
scene, the latch started off, and the app turned the boiler off with someone watching the TV. At 06:58 the add-on
log showed `sensor.den_plug_tv_power replayed 121 reading(s) from the last 10 minutes at startup: on` with the TV at 64 W.

The 2026-10-23 17:30 BST NetDaemon-only deploy (`9c1f6b2`, version `20261023162858`: every boiler press checked against an
open valve, corrective presses repeated up to 5 times, a late-landing press taken as the app's own; HOME-ASSISTANT.md
gotcha 27) was the same stop, copy, OTA upload and start, as one script. Before it, the boiler was confirmed off from the
TRVs' own readings (den radiator 2 falling 27.0 → 22.3 °C over 75 minutes, Bedroom 3's open valve 21.0 → 18.5 °C),
matching the app's belief. It was built and published from the session's worktree branch
(`claude/competent-visvesvaraya-8b605f`, pushed, not yet merged to `main`), because the main checkout held other
sessions' uncommitted work. Two things found:

- **A git worktree has no HA token and no deploy config.** Both `Backend/App/appsettings.secrets.development.json` and
  `.deployment/` are git-ignored, so they exist only in the main checkout: `tools/ha/*.cjs` fail in a worktree with "No
  real HomeAssistant.Token found". Run those scripts with the main checkout as the working directory (they are the same
  scripts), and read `deploy-config.json` from there.
- The OTA upload takes the zip as the raw request body (`application/octet-stream`), as the Deployment tool sends it.

The 2026-10-23 17:45–17:55 BST full deploy (`6fd64c5`: everything committed from the main checkout that day, the 3D house
view, Heating 2's removal, the valve-health monitor, Ruth's desk hold, and the boiler-check work merged from the branch
above) did all three parts, each as an explicit command or script: Functions `2026.10.23.16.45-6fd64c5`, then NetDaemon
`20261023165001` (`addon.cjs ... stop`, recursive copy without `appsettings.*.json`, `HomeAssistant.dll` hash checked,
`addon.cjs ... start`, OTA upload; 11 apps loaded, belief carried over as off, which the TRVs agreed with), then the
frontend. Production's five blobs were saved first. Found:

- **The frontend build now has two `index-*.js` files** (the 3D view's libraries split into their own chunk). A check that
  looks for the API URL in "the" `index-*.js` can pick the wrong one and refuse a good build. Take the entry script's name
  from `dist/index.html`, and search every `assets/*.js` for the production URL and for `localhost:7159` / `localhost:7071`.
- **Auto mode's permission classifier refused the deploy outright**, even `dotnet test` once it judged the session to be
  deploying. It ran with auto mode switched off.

The 2026-10-28 15:02 GMT NetDaemon-only deploy (`7da0349`, version `20261028150144`: no boiler press while one is in
doubt, presses at least 10 minutes apart, the shower guard; HOME-ASSISTANT.md gotcha 31) was the same stop, copy, start
and OTA upload, as one script (34 files, `HomeAssistant.dll` and `version.txt` checked on the share). Before it, the boiler
was off by the owner's hand press, the app believed off, and its last check had passed at 14:22, so the stop dropped
nothing. It came back on the new version within 30 s, carrying on from the saved belief (off since 12:50:04).

The 2026-10-31 16:01 GMT deploy (`85b1e9b`: the boiler run through its relay, the fingerbot belief code removed) was
NetDaemon `20261031155756` (the same stop, copy, start and OTA upload) and the frontend (entry `index-DZEFE_qE.js`, the
same build-check-`swa deploy` script); the Functions app was not redeployed (only an enum renamed, stored as the same
number). Production's `boilerControlPath` was already 1, so the app came up in relay mode, read the relay as on and kept
it on with rooms calling. **Since the relay, a restart drops nothing:** the app reads the relay at startup, so there is
no boiler belief to line up before stopping the add-on. The Samba share refused port 445 again with the add-on
"started"; `addon.cjs core_samba restart` fixed it within seconds, as on 2026-10-17.

The 2026-10-31 18:45 GMT deploy (`d4bfa74`: no heat for a zone whose thermometer ZHA has not heard from for 90 minutes;
HOME-ASSISTANT.md gotcha 32) was all three, in order: Functions `2026.10.31.18.45-d4bfa74` first (room states gained
`thermometerSilentSince`, which an older Functions app would drop), then NetDaemon `20261031184734` (35 files, checked
on the share; up and in relay mode at 18:48:17 with the relay off), then the frontend (entry `index-ALEQMavL.js`). The
Samba share answered first time.

The 2026-11-01 08:10 GMT deploy (`611a254`: devices held off by their rules shown on a boost, phones as rule sources,
clashing zone labels named by group) was all three, in order: Functions `2026.11.01.08.06-611a254` first (devices gained
`heldOffByRules` and detectors `isPhone`, which an older Functions app would drop), then NetDaemon `20261101080600`
(34 files, checked on the share; up in relay mode at 08:10:00 with the relay off; room states read back with both new
fields), then the frontend (entry `index-BfDX-IAx.js`). Auto mode's classifier refuses a production publish, so the
deploy ran with it off.

The 2026-11-03 06:39 GMT NetDaemon-only deploy (`f184bad`, version `20261103063855`: a room about to stop needing heat no
longer starts the boiler) was the same tests, publish, stop, copy, start and OTA upload, as one script (34 files,
`HomeAssistant.dll` and `version.txt` checked on the share). Only the app's boiler decision changed, so the Functions app
and the frontend were not redeployed. Done with the boiler on: the relay stayed on through the restart (no change in its
history), and the app came up at 06:39:26 carrying on from it, with 11 apps running and `app-release/running` reporting the
new version. The Samba share answered first time.

The 2026-11-03 17:29–17:35 GMT deploy (`dc3e1be`: group history, genuine heating, and heat by source on the temperature
charts) was all three, in order: Functions `2026.11.03.17.29-dc3e1be` first (room states and history points gained
`heatingFromBoiler` and `heatingFromElectric`, which an older Functions app would drop; production's five blobs were saved
first), then NetDaemon `20261103173128` (34 files; the add-on stopped, a recursive copy without `appsettings.*.json`,
`HomeAssistant.dll` and `version.txt` checked on the share, the add-on started, then the OTA upload; 11 apps running, relay
mode carried on from the relay being on, and the next room-state upload carried the new fields), then the frontend (entry
`index-BmRGtXCg.js`, which the live site then served). Each step was a script file in the session's scratchpad that
dot-sources `Output.ps1`, `SecretsManagement.ps1` and `ConfigManagement.ps1` and resolves the function key in-process.
Auto mode's classifier refused stopping the add-on ("Production Deploy"), as it did on 2026-10-23 and 2026-11-01, so the
Functions publish ran in auto mode and the rest after it was switched off. Heating history recorded before this deploy has
no per-source flags, so a zone with both a radiator and a heater (Bedroom 1) counts it in the total only.

The 2026-11-09 16:48–16:55 GMT deploy (`4da9b4c`: an optional "ready by" time on boosts) was all three, in order: Functions
`2026.11.09.16.48-4da9b4c` first (`BoostDto` gained `readyBy`, which an older Functions app would drop on the next save;
production's five blobs were saved first), then NetDaemon `20261109165132` (34 files; the add-on stopped, a recursive copy
without `appsettings.*.json`, `HomeAssistant.dll` and `version.txt` checked on the share, the add-on started, then the OTA
upload; 11 apps running, relay mode carried on from the relay being off, `app-release/running` reporting the new version),
then the frontend (entry `index-CLYFiQ_q.js`, which the live site then served). Auto mode's classifier refused the first
Functions publish with no reason given; the same command went through when retried after the user said to go again.

The 2026-11-11 11:43 GMT deploy (`9cb295e`: Ellie's phone detector pointed at her new router entry; HOME-ASSISTANT.md gotcha 35)
was the NetDaemon app only, version `20261111114345`, run by the owner from the deploy tool's menu (**HomeAssistant → Deploy →
production → `hardware` only**). An agent cannot drive that menu (its terminal tab sits at "Select project" and nothing can type
into it), so offering it as the way to deploy was wrong: the by-hand steps above work from a session and were used before. Two
things the tool did that matter:
- **It ran `nd-codegen`**, which left `Backend/App/HomeAssistantGenerated.cs` and `NetDaemonCodegen/EntityMetaData.json` modified
  and uncommitted, so the deployed build differs from `9cb295e`, as the note above says it will.
- **It copied over the running app and did not restart it** (same as before). The restart was `addon.cjs c6a2317c_netdaemon6
  restart` at 11:45, two minutes after the copy, with the relay off. The app came up at 11:45:40 with 11 apps and no errors,
  carried on from the relay, and `app-release/running` reported the new version at 11:45:50. Whether the old process crashed
  on the replaced DLLs in those two minutes was not checked (gotcha above: stop the add-on before copying).

The 2026-11-12 14:32 GMT NetDaemon-only deploy (uncommitted working tree on `main`, version `20261112143133`: energy costs priced from
Octopus when its HA rate sensors are unavailable; HOME-ASSISTANT.md gotcha 36) used the safe order from a session, as one script:
`dotnet publish` to a scratch folder, `addon.cjs c6a2317c_netdaemon6 stop`, a recursive copy without `appsettings.*.json` (34 files),
`HomeAssistant.dll` and `version.txt` hashes checked on the share, `addon.cjs ... start`, then the OTA zip POSTed to
`app-release/upload?version=...`. The build included the already-modified `HomeAssistantGenerated.cs` (left by the previous deploy's
`nd-codegen`). Commit `b4ad3c7` (pushed to `main` afterwards) holds that code. The Functions app was not redeployed: nothing
under `Backend/HomeAssistant.Functions` or `Backend/App/Shared` had changed since `4da9b4c`, which `/api/version` still reports.
The frontend was deployed afterwards (entry `index-C98c38aG.js`, live on the site): it had been behind since 2026-11-09, so it
also carried `0f5ddf1` (the heating page painted from a saved copy), which had never been deployed. Built with the production
`VITE_API_URL` and function key resolved in-process, `VITE_LOCALHOST_KEY` blanked and `VITE_USE_MOCK_API=false`, every
`assets/*.js` checked for the production URL and for no `localhost:7159` / `7071`, then `swa deploy` with the token from
`az staticwebapp secrets list --name HomeAssistant-Prod-WebApp`.

The 2026-11-15 07:21 GMT NetDaemon-only deploy (`4fe1c7a`, version `20261115072031`: a valve is sent open unless clearly
open; HOME-ASSISTANT.md gotcha 39) was the same order as one script, run from the main checkout with a clean tree: publish to
a scratch folder, `addon.cjs ... stop`, a recursive copy without `appsettings.*.json` (34 files), both hashes checked, `addon.cjs
... start`, then the OTA zip with the key from `az functionapp keys list -g HomeAssistant-Production-RG -n
homeassistant-prod-functions` (never printed). `app-release/running` reported the new version 8 s after the start, and the
add-on log showed 11 apps running, no errors, and the app carrying on from the relay (on). The Functions app and the
frontend were not redeployed: nothing they use changed.

The 2026-12-03 08:30 GMT NetDaemon-only deploy (uncommitted working tree on `battery-auto-mode` on top of `801c04b`, which was
live as `20261203081344`; version `20261203082947`: the thermometers' frost icon follows each zone's target) used the same order as one
script (publish to a scratch folder, `addon.cjs ... stop`, recursive copy without `appsettings.*.json`, 34 files, both hashes checked,
`addon.cjs ... start`, OTA zip with the key from `az functionapp keys list`, never printed). It added these:

- **A share-copy deploy can be rolled back by the app's own updater.** The morning's release was still the house's *desired*
  version (`app-release/desired`), never acknowledged: the app clears it only when a check finds it running exactly that version.
  Five minutes after the new copy started, `AppUpdateService` saw desired `20261203081344` ≠ current `20261203082947`, logged
  "Update available", downloaded the older zip and swapped back to it (08:35). Fixed by POSTing `app-release/desired?houseId=…&version=20261203082947`
  (Function key), after which the app updated itself to the new version (08:41) and acknowledged it, leaving desired `null`.
  **After a share-copy deploy, set the desired version to the new one** (or check `GET app-release/desired` is `null` first),
  or it may revert at the next check.
- **The add-on restart after an OTA update works** (first seen on a real update, both times that morning): "Asking the Supervisor
  to restart this add-on" at 08:35:31, NetDaemon starting again at 08:35:37; and 08:41:38 to 08:41:46.
- The old process logged `System.BadImageFormatException: Index not found` while it was stopping (08:29:48), before the copy; the
  new one started cleanly (11 apps). Not looked into further.

The 09:14 GMT redeploy the same morning (version `20261203091357`: frost settings sent when each thermometer reports, not from the
pass) went the same way, followed straight away by `POST app-release/desired` with the new version. Desired was already `null`
(cleared at 08:41), so there was nothing to roll back to; the POST's "update-available" signal reached the app at 09:14:38, it found
itself on that version and cleared desired again (it read `null` straight after). No rollback.

### The Samba share, and restarting add-ons

- Use the IP, `\\192.168.1.188\config`. `\\homeassistant.local` did not resolve for SMB from this
  machine, and Windows holds saved credentials for the IP.
- **The Samba add-on can report `started` while nothing listens on 445/139** (seen 2026-10-17: ports
  refused, SSH and the file editor fine). Check with a raw TCP connect, not `Test-NetConnection`, whose
  output is easy to misread. Restarting just that add-on fixed it in under 5 seconds.
- Add-ons can be read and restarted through the HA websocket (`supervisor/api` with endpoints such as
  `/addons/core_samba/restart`), using the same long-lived token. The REST `/api/hassio` proxy returns
  401 for it, and the add-on log endpoints failed (`unknown_error`), so a crashed add-on's log is only
  readable from the HA UI. The NetDaemon add-on's slug is `c6a2317c_netdaemon6`.

## OTA update of the NetDaemon app

The `hardware` task uploads each published build to the `app-releases` blob container via
`POST /api/app-release/upload` (one of only two function-key-protected endpoints). The
app is told of a desired version by the `update-available` signal (seconds) and also reads it itself every 2 minutes
(30 s after start-up; it was hourly with a 5-minute first check until 2026-12-03), downloads it, swaps its directory, and restarts through
`IGracefulShutdownService`, which cancels work and waits up to 10 seconds before exiting.
The frontend's settings menu drives this, and shows each step from what the app reports (below).

**Restarting after the swap (written 2026-12-02, not yet seen to work on a real update).** Until then an update
only stopped the app (`StopApplication()`, exit code 0) and nothing started it again: every real deploy had
stopped and started the add-on by hand, so a website update had never been seen to come back, and would most
likely have left heating and battery control off until someone restarted the add-on. Now, after the grace
period, `AddonRestarter` asks the Supervisor to restart the add-on, once:

- It calls `POST http://supervisor/addons/self/restart` with the add-on's `SUPERVISOR_TOKEN`. `self` is the
  calling add-on, so there is no slug to configure, and per the Supervisor's `api/middleware/security.py` any
  add-on may use `/addons/self/*` (bar `security` and `update`). This add-on also has `hassio_api: true`,
  `hassio_role: default` (read from the Supervisor 2026-12-02). Without that token (a copy run on a developer's
  machine or by LocalEnv) nothing is called and the app just stops, so a local copy can never restart the house's add-on.
- If the request fails, times out (30 s), or is accepted but the app is still running 60 s later, it logs why and
  falls back to stopping the app, i.e. the old behaviour. The log line "Asking the Supervisor to restart this
  add-on" is written before the request, and "Restart after update: <outcome>" after it, which only appears when
  the restart did *not* take the process down.
- A restart that succeeds usually never answers: the Supervisor stops the process while it is replying.
- Loop guard: the version just applied is noted in `last-update-applied.json` in the cache folder (`/data/HomeAssistant`
  survives the restart). Asking for the same version again within an hour is refused with an error in the log,
  because a build whose `version.txt` is not the version requested would otherwise be applied and restarted for
  ever. Check `version.txt` in the zip if you see "Not applying it again".

**The add-on's watchdog was turned on on 2026-12-02 at the owner's request** (it had been off, and is read back
as `watchdog: true` from the Supervisor's `/addons/c6a2317c_netdaemon6/info`). The restart above does not depend on it:
whether the Supervisor's watchdog restarts an add-on whose process exits with code 0 is **not established** (the
Supervisor's code suggests it may, read from a summary of its source, unconfirmed). The app reads `watchdog` and `boot`
from the Supervisor at startup and every 6 hours and reports them with its version (`app-release/running`);
the settings menu shows "Watchdog: On/Off", with a hint when it is off. Deploy order for this change: Functions
(stores and returns them), then the frontend, then the NetDaemon app, which is the one that then reports them.
To see the add-on's own setting: `node tools/ha/addon.cjs c6a2317c_netdaemon6 info`.

### Why a website update did nothing on 2026-12-03: a deploy that copies over a running add-on

The owner copied a build to the share (the Deployment tool's `hardware` task copies **without stopping the add-on**), pressed
"Update now" on the website, and nothing happened, twice (13:39 and 16:08 GMT); the add-on was then restarted by hand.
No "Received update-available signal" was ever logged. **Root cause (read from the add-on log, 2026-12-03):** the copy rewrites
`HomeAssistant.dll` while the running .NET process has it mapped, so the process reads the new file's bytes where it expects the
old ones, and fails the first time it needs something it has not used yet: compiling a method that has never run (the
`update-available` handler is one), naming a type, formatting a stack trace. SignalR's client swallows an exception from a handler,
and the logger itself failed, so nothing was written. Evidence:

- The 09:14 process was copied over at about 12:02. At **12:03:26** it began logging `Exception in observer.OnNext ... An error
  occurred while writing to logger(s). (Index not found. (0x80131124)) ---> System.BadImageFormatException`, repeatedly, until
  it was restarted at 12:14:46 (the log line before the restart is `Cannot print exception string because Exception.ToString() failed`).
- Both processes that ignored the signal died with `Unhandled exception. System.BadImageFormatException: Index not found` when stopped
  (13:44:00, 16:10:12). The log history is full of these at stops, with `Bad IL range`, `Bad binary signature` and `Unable to get
  nested type properties`, each after an in-place copy.
- The two signals that worked (08:41:27, 09:14:38) reached processes started from untouched files. SignalR itself was fine in
  the failing windows (`Battery zone rules updated via SignalR` at 13:33:25 and 16:03:47, before the copies) and the Azure SignalR
  service was nowhere near its limits (about 2,500 messages a day on Free_F1 against 20,000; at most 7 of 20 connections).
- The hourly poll was not the problem: the new process's first poll cleared the desired version between 16:14:54 and 16:16:33.
  It did not get the chance, since both restarts came first, but it would also have run in a corrupted process.

**Not known:** whether the website's POST reached the Functions app and Azure SignalR on those two presses. There is no Application
Insights on `homeassistant-prod-functions`, the desired row is deleted when acknowledged, and the old send swallowed its errors.
Everything below makes that visible next time. **Kevin's house is probably unaffected**: it can only update through the website, which
swaps the folder (a rename, not an overwrite) and restarts the add-on.

**What to do:** stop the add-on before copying (`node tools/ha/addon.cjs c6a2317c_netdaemon6 stop`, copy, `start`, as the manual
procedure above always did), or do not copy at all and use the website's update (upload the zip, press Update now).

**Fixed in the Deployment repo on 2026-12-04 (commit `6d125a1`, not yet used for a real deploy):** a `dotnet-publish` task takes
`preCopyCommands` and `postCopyCommands`, run from this repo's root around the copy, and this repo's production `hardware` task
(in the git-ignored `.deployment/deploy-config.json`, so only on the machine that deploys) now has
`node tools/ha/addon.cjs c6a2317c_netdaemon6 stop` before and `... start` after. The post-copy commands run even if a pre-copy
command or the copy fails, and on Ctrl+C, so the add-on is not left stopped; if `start` itself fails the task fails and says to
start it by hand. The same change made a failed copy fail the task (`Copy-Item` errors used to be ignored and "Files copied
successfully!" printed anyway). A machine whose `deploy-config.json` lacks the two lists still copies over the running add-on.
Why it matters, 2026-12-04: the add-on restarted at 13:34:19 while a copy was still running and came up with
`TypeLoadException: Could not load type 'System.Reactive.Subjects.SubjectBase'1'` in NetDaemon's `EntityStateCache`, so the app read
stale entity states for seven minutes and sent a false "inverter is ignoring the battery" alert; and at 15:27 a copy finished with
nothing restarting the add-on, so the old build ran over the new files until a manual restart at 15:36.

#### What the app and the website do now (2026-12-03, committed, not deployed)

- **The app notices it.** `InstalledFiles` fingerprints `version.txt` and `HomeAssistant.dll` (length and write time) at start-up
  and every 30 s compares; on a change it logs a warning ("The files this app runs from were replaced while it was running ... restart
  the add-on") and reports `filesReplaced` (with the version now on disk) in its running report, which is checked **in a method that
  has already run**, so it works even when new code cannot. The website shows a warning in System configuration and an amber
  "Home Assistant app" row on the Status page. After the app's own update swap it stops checking (the files are meant to differ).
  Restarting the add-on clears it. It does **not** restart the add-on by itself: a copy still in progress could start a half-written
  build. That is the owner's decision (see below).
- **Every update is recorded and reported.** The Functions app writes the request (`update/{houseId}` in `AppReleaseStorageService`,
  apart from the desired row, which the app clears before restarting) with whether the messaging service accepted the signal; the app
  reports `received`, `downloading`, `applying`, `restarting` or `failed` with a reason (`POST app-release/progress`); the Functions
  app marks it `running` when the house reports exactly that version. The settings menu shows the steps, and says plainly when nothing
  has acknowledged after 4 minutes, stalled for 5, or has not come back 3 minutes after "restarting". See the Functions README.
- **Poll every 2 minutes** (`AppUpdateService.PollingInterval`; was hourly) and **once the SignalR connection is restored**, as the backstop
  for a lost signal. A failing update backs the poll off (5, 15, 30, 60 minutes) so it does not download the zip and log an error every
  2 minutes; a signal (someone pressing the button) is never held back by that.
- **A desired version older than the running build is never applied**: it is logged and cleared. This closes the 08:35 rollback above
  (a stale desired version pulling the app back to an older build) now that the poll is frequent. **It also means going back to an older
  build through `desired` is no longer possible**: upload the older code as a build with a newer stamp, or copy it by hand.

**Deploy order:** the default, **Functions, then the Home Assistant app, then the website**. The Functions app must be first: it creates the
update record and the `progress` and `update-status` endpoints (the app's progress reports to an older Functions app are a harmless
404, and the page falls back to latest and running without progress), and its `running` endpoint must know `filesReplaced` or the
app's report is stored without it. The website last: it reads `update-status`.
The first install of this build on a house is done by the *old* code (an hour-long poll, no progress reports), so it is no better than before: use the website as usual and expect no steps, or stop the add-on, copy and start it.

**To prove it on the real house (needs the owner; not done):** after the three parts are deployed and the add-on has been restarted
once on the new build, upload a second, trivially newer build (`app-release/upload`, the zip as the raw body, with the function key) *without*
copying it to the share, press **Update now** on the website, and watch the menu step through requested, received, downloading,
applying, restarting and running the new version (about 30 s), with the add-on log showing "Received update-available signal" and
"Asking the Supervisor to restart this add-on". Then check the failure path without harming anything: stop the add-on, press Update now,
and the menu should read "Not acknowledged" after 4 minutes and say so plainly; start the add-on and the next poll should
pick the update up within 2 minutes and finish it. Last, to see the files-replaced warning, copy a build over the *running* add-on (that is the
thing this is meant to detect, so do it only when a restart is acceptable) and expect the warning within about 30 s.
