# Set up the whole system on the server PC

The **server PC** is the dedicated machine that will run **everything** — the source code, the build, the PostgreSQL database, the API, and the dashboard — as auto-starting Windows services. It is **not** your development PC; your dev PC only hands the code over once and is then uninvolved.

Do every step **on the server PC**, in an **elevated PowerShell** (Run as administrator), unless a step says otherwise.

Throughout this guide, **`<SERVER-IP>`** means that PC's own LAN address. Find it by running this **on the server PC**:
```powershell
Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike '169.254.*' -and $_.IPAddress -ne '127.0.0.1' } | Select-Object IPAddress
```
Note that address down — you'll use it in the browser and when installing agents. (The setup script puts it into the certificate automatically, because the script runs on this same PC.)

---

## Step 1 — Get the code onto the server PC

Pick one:

**A. Copy the folder (simplest — nothing needs pushing).** From your dev PC, with the server PC reachable as a share (replace `<SERVER-PC>` with its name or IP):
```powershell
robocopy V:\desk-monitor \\<SERVER-PC>\c$\DeskTime\desk-monitor /E `
  /XD node_modules .next bin obj artifacts .dev .run .git logs .vs
```
(Leave out the heavy, regenerated folders — the build on the server PC rebuilds them from source. A USB copy works the same way.)

**B. Via GitHub** (only if the latest changes have been committed and pushed). On the server PC:
```powershell
git clone https://github.com/vschauhan0/Desk-time.git C:\DeskTime\desk-monitor
```

Either way the code should end up at **`C:\DeskTime\desk-monitor`** on the server PC.

---

## Step 2 — Install the prerequisites

```powershell
winget install Microsoft.DotNet.SDK.10
winget install OpenJS.NodeJS.LTS
winget install PostgreSQL.PostgreSQL     # database server + psql
winget install nssm                      # runs the API & dashboard as Windows services
```
Close and reopen PowerShell, then confirm each is on the PATH:
```powershell
dotnet --version   # 10.x
node --version     # v20+   (v24 tested)
psql --version     # 14+
nssm --version
```

---

## Step 3 — Create the database login

The setup script creates the **database**, but PostgreSQL needs the **`niss` role** first. Run `psql` as the `postgres` superuser (it will ask for the postgres password you set during install):
```powershell
psql -U postgres -c "CREATE ROLE niss LOGIN PASSWORD 'choose-a-strong-password';"
psql -U postgres -c "ALTER ROLE niss CREATEDB;"
```

---

## Step 4 — Run the setup script

From the repo root on the server PC, elevated:
```powershell
cd C:\DeskTime\desk-monitor
.\deployment\scripts\Setup-ServerService.ps1 -DbPassword 'choose-a-strong-password' -CreateDatabase
```

One command does all of this:
- checks the prerequisites,
- opens the Windows firewall for **8443** (API) and **3000** (dashboard),
- creates the self-signed LAN certificate (with the server PC's own IP and name in it),
- builds the dashboard, publishes the API to `C:\NISS\api`, applies the database migrations,
- registers and starts two **auto-start** services that restart on failure and survive reboot/logoff:
  - **DeskTime - NISS.Api** — the HTTPS API on 8443
  - **DeskTime - NISS.Dashboard** — the dashboard on 3000
- health-checks both and prints the dashboard URL.

---

## Step 5 — Verify it is running

```powershell
Get-Service NISS.Api, NISS.Dashboard      # both: Status Running, StartType Automatic
```
Then from **any PC on the LAN**, open (using the server PC's own address):

> **http://`<SERVER-IP>`:3000**

First login is user **`admin`**. The one-time password was printed on the API's first start:
```powershell
Get-Content C:\NISS\logs\NISS.Api.out.log | Select-String admin
```
Change it immediately under **Settings → Administrators**.

---

## Step 6 — (optional) Turn on self-service agent enrollment

If you want employees to install the agent by picking their name (no token), set a shared key before building the installer. Edit `C:\DeskTime\desk-monitor\server\NISS.Api\serversettings.local.json` (create it if absent):
```json
{ "Enrollment": { "SelfServiceEnabled": true, "SiteKey": "a-long-random-key" } }
```
Restart the API service so it picks up the key:
```powershell
nssm restart NISS.Api
```
Then build the installer with the same key (see [installation.md](installation.md#option-a--self-service-gui-installer-employee-picks-their-name)).

---

## Managing the services later

| Task | Command |
|---|---|
| Status | `Get-Service NISS.Api, NISS.Dashboard` |
| Stop / start | `nssm stop NISS.Api` / `nssm start NISS.Api` (same for `NISS.Dashboard`) |
| Restart after a config change | `nssm restart NISS.Api` |
| Logs | `C:\NISS\logs\NISS.Api.out.log`, `NISS.Api.err.log` (same for the dashboard) |
| Remove a service | `nssm stop NISS.Api` then `nssm remove NISS.Api confirm` |
| Rebuild after new code | re-run `Setup-ServerService.ps1` (add `-SkipBuild` to only re-register/restart) |

In `services.msc` the two entries show as **DeskTime - NISS.Api** and **DeskTime - NISS.Dashboard**.

---

## Troubleshooting

- **"NSSM is not on PATH"** — install it (`winget install nssm`), reopen PowerShell, re-run the script.
- **API service won't start** — read `C:\NISS\logs\NISS.Api.err.log`. Usually the database connection string: check PostgreSQL is running and the `niss` password matches what you passed as `-DbPassword`.
- **Dashboard service won't start** — read `C:\NISS\logs\NISS.Dashboard.err.log`. It runs from the repo folder, so **don't move or delete `C:\DeskTime\desk-monitor`**.
- **Can't reach it from another PC** — confirm the firewall rules exist (`Get-NetFirewallRule -DisplayName 'NISS*'`) and that you're using `https://…:8443` for the API and `http://…:3000` for the dashboard.
- **Certificate warning in the browser** — expected with a self-signed LAN cert on the dashboard over HTTPS; the dashboard itself runs on plain `http://…:3000` on the LAN. Agents pin the cert by its SHA-256 thumbprint instead of trusting a CA.
