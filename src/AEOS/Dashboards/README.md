# Aeos Dashboards Adapter
This application connects gathers data and communicates with Nedap and additional Innovatrics' integrations. Has Locker Management UI and allows to assign, unassign and unlock a locker.

## Development
To run the application locally, follow these steps
 - open terminal
 - navigate to /src/Dashboards
 - run `dotnet run`

### Run locally against a real AEOS
`run-local.sh` starts Dashboards on your machine against a real AEOS server without putting the address or
credentials into `appsettings.json`. Keep `appsettings.json` with placeholders only.

1. Create `src/AEOS/Dashboards/.env.local` (it is gitignored, never commit it):
   ```bash
   AEOS_USER='<aeos-ws-user>'
   AEOS_PASS='<aeos-ws-password>'
   # optional, used when the script is called without a host/IP:
   AEOS_WSDL='https://<aeos-host>:8443/aeosws?wsdl'
   ```
   then `chmod 600 .env.local`.
2. Run it with the AEOS host or IP:
   ```bash
   cd src/AEOS/Dashboards
   ./run-local.sh <aeos-host-or-ip>          # https://<aeos-host-or-ip>:8443/aeosws?wsdl
   ./run-local.sh <aeos-host-or-ip> <port>   # custom AEOS web service port
   ./run-local.sh                            # uses AEOS_WSDL from .env.local
   ```
3. Open `http://localhost/` (Locker Analytics), `http://localhost/lockerManagement` or `http://localhost/swagger`.
   Port 80 is hard-coded in `Program.cs`.

If AEOS is only reachable through a jump host, open an SSH tunnel first and run against `localhost`:
```bash
ssh -N -L 8443:<aeos-ip>:8443 <user>@<jump-host>
./run-local.sh localhost
```
(The AEOS certificate will not match `localhost`; the AEOS client does not validate certificates, so this works.)

**Safety defaults.** The script is read-only towards AEOS unless you say otherwise:
- `AllowChanges=false`: the assign / release / unlock endpoints return 403, so nothing changes in AEOS.
- `AnalyticsReporting:Enabled=false`: no locker snapshots are sent to the external analytics host.
- Logs go to `src/AEOS/Dashboards/logs/` (gitignored).

To allow changes deliberately: `ALLOW_CHANGES=true ./run-local.sh <aeos-host-or-ip>`. The script asks you to type `YES` first.

Local overrides (for example the real AEpu host names of the infopoint controllers) go in
`src/AEOS/Dashboards/appsettings.local.json`. It is gitignored, loaded after `appsettings.json` when present, and never published.

### Infopoint screens (`LockerExperiences`)
Touchscreen pages per AEpu controller at `http://<host>/controller/{controllerId}` (1024 x 600). A person logs in at the
controller (AEOS event 238, face / QR code / palm); the screen then shows their lockers for that controller and its actions.
`/controllers` lists the configured controllers, `/controllers/preview` shows every screen state with fake data.

- Screen types: `bikeLocks`, `courierDeliveryFood`, `courierDeliveryMail`, `cloakRoom`, `personalLocker`. A controller's type
  comes from `customScreen` on its locker groups, or from `screenType` on the controller.
- `Controllers[].aepuHostName` must match the `HostName` AEOS reports for the controller's events.
- Languages: English (default), Slovak, Spanish (`wwwroot/infopoint/i18n.js`). The screen returns to English after each session.
- AEOS users with the Maintainer role get a maintenance mode (unlock / release / assign, each confirmed).

Writes to AEOS (unlock, assign, release) pass three checks, in this order:
1. `LockerExperiences:DryRun=true`: simulated in memory, AEOS is never called. Test logins are available on the screens.
2. `AeosDashboards:AllowChanges=false`: refused.
3. `LockerExperiences:RealWriteLockers`: only the locker names listed (`"*"` = all; empty = none) are written.

`appsettings.json` ships with `Enabled=false`, `DryRun=false` and an empty `RealWriteLockers`, so nothing is written.
The AEOS server and the AEpus need correct time (NTP): logins are matched by event time.

 ## Deployment
 To deploy the application, follow these steps
 - open terminal
 - navigate to /src/Dashboards
 - run `dotnet publish -c Release -r win10-x64 --self-contained true -p:ReadyToRun=false -p:PublishSingleFile=true -p:PublishTrimmed=false -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true`

### Deploy to Docker
- navigate to the root of this repo
- run the following commands
 - `docker build -f src/AEOS/Dashboards/Dockerfile -t registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:1.4 .`
 - `docker tag registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:1.4 registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:latest`
 - `docker push registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:1.4`
 - `docker push registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:latest`

### Deploy to Docker on Arm
- navigate to the root of this repo
- run the following commands
 - `docker build -f src/AEOS/Dashboards/arm.Dockerfile -t registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:1.4-arm .`
 - `docker tag registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:1.4-arm registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:latest-arm`
 - `docker push registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:1.4-arm`
 - `docker push registry.gitlab.com/innovatrics/smartface/integrations-aeosdashboards:latest-arm`

## Usage
Add the following pattern to an existing docker compose:

```
      
  ...

  sf-station:
    image: ${REGISTRY}sf-station:${SFS_VERSION}
    container_name: SFStation
    restart: unless-stopped
    ports:
      - 8000:8000
    env_file: .env.sfstation

  aeosdashboards:
    image: ${REGISTRY}integrations-aeosdashboards:[version]
    container_name: SFAeosDashboards
    restart: unless-stopped
    ports:
      - 8020:80
    env_file: .env.aeosdash

networks:
  default:
    external:
      name: sf-network

```

Sample content for .env.aeosdash
```
AeosDashboards__AllowChanges=true
AeosDashboards__Aeos__Server__Wsdl=https://<host>:8443/aeosws?wsdl
AeosDashboards__Aeos__Server__PageSize=100
AeosDashboards__Aeos__Server__User=
AeosDashboards__Aeos__Server__Pass=
AeosDashboards__Aeos__Integration__SmartFace__IdentifierType=Biometric_employee
AeosDashboards__Aeos__Integration__Sharry__IdField=UUID
AeosDashboards__Aeos__Web__WebRefreshPeriodMs=10000
AeosDashboards__Aeos__RefreshPeriodMs=60000
AeosDashboards__LockerManagement__Enabled=true
AeosDashboards__LockerManagement__GroupConfiguration__0__groupName=6thFloor
AeosDashboards__LockerManagement__GroupConfiguration__0__allowUnlock=true
AeosDashboards__LockerManagement__GroupConfiguration__0__groupLayout__0__row=6-101, 6-102, 6-103, 6-104,6-105, 6-106, 6-107, 6-108, 6-109, 6-110, <spacer>, 6-111, 6-112, <bigspacer>, 6-113, 6-114
AeosDashboards__LockerManagement__GroupConfiguration__0__groupLayout__1__row=6-201, 6-202, 6-203, 6-204,6-205, 6-206, 6-207, 6-208, 6-209, 6-210, <spacer>, 6-211, 6-212, 6-213, 6-214, 6-215
AeosDashboards__LockerManagement__GroupConfiguration__0__groupLayout__2__row=6-301, 6-302, 6-303, 6-304,6-305, 6-306, 6-307, 6-308, 6-309, 6-310, <spacer>, 6-311, 6-312, 6-313, (xl)6-314
AeosDashboards__LockerManagement__GroupConfiguration__0__groupLayout__3__row=6-401, 6-402, 6-403, 6-404,6-405, 6-406, 6-407, 6-408, 6-409, 6-410, (s)6-411, (s)6-412, (s)6-413, (s)6-414, (s)6-415, <smallspacer>, 6-416

```