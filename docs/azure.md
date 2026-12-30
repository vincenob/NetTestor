# Running TakeSplitter on Azure (the iPhone path)

The hosted mode is one container: web page, Microsoft sign-in, OneDrive access through Microsoft
Graph, and the worker that downloads, analyzes, cuts and uploads. You open it in Safari, pick a OneDrive
folder, tap Start, and the takes land in a `Takes` folder next to the footage.

## Deployed image

The GitHub Actions workflow `.github/workflows/container.yml` builds the image on every push and
publishes it as `ghcr.io/vincenob/nettestor:latest` plus a `:<sha>` tag. The package must be public
for Container Apps to pull it anonymously. To roll out a new build:

```bash
az containerapp update -n takesplitter -g takesplitter-rg --image ghcr.io/vincenob/nettestor:<sha>
```

`deploy/azure/deploy.sh` takes the same image through `IMAGE=...`; without it, it builds the
source in Azure.

## What you need

- An Azure subscription and the Azure CLI (`az`) signed in on any computer. The deploy script builds
  the container in the cloud, so Docker is not needed locally.
- A Microsoft account whose OneDrive holds the footage. Personal accounts work as is. A work or school
  account may need an administrator to consent to the file permission once.

## 1. First deploy (gets you a hostname)

```bash
./deploy/azure/deploy.sh takesplitter-rg westeurope takesplitter
```

This creates a resource group, a Container Apps environment, a storage account with a file share
mounted at `/data`, builds the image and starts the app with one always-on replica of 2 vCPU and
4 GiB. The script prints the app URL and the redirect URI, for example
`https://takesplitter.<hash>.westeurope.azurecontainerapps.io/signin-oidc`. Opening the URL now shows a
setup page, because sign-in is not configured yet.

## 2. Register the app for Microsoft sign-in

In the [Microsoft Entra admin center](https://entra.microsoft.com), go to Identity, Applications,
App registrations, New registration:

1. Name: TakeSplitter.
2. Supported account types: **Accounts in any organizational directory and personal Microsoft
   accounts**. Choose the single tenant option instead if only your work account will use it.
3. Redirect URI: platform **Web**, value is the `/signin-oidc` URL the script printed.
4. Register, then copy the **Application (client) ID**.
5. Certificates & secrets, New client secret. Copy the secret **value** now; it is shown once.
6. API permissions, Add a permission, Microsoft Graph, Delegated: `Files.ReadWrite`, `User.Read`,
   `offline_access`. For a work tenant, click Grant admin consent if you can, or ask an admin.
7. Authentication: under Front-channel logout URL you can leave it empty. Make sure ID tokens is
   not required to be ticked; the app uses the authorization code flow.

## 3. Second deploy (turns sign-in on)

```bash
AZ_CLIENT_ID=<application id> AZ_CLIENT_SECRET=<secret value> ./deploy/azure/deploy.sh takesplitter-rg westeurope takesplitter
```

Set `AZ_TENANT_ID=<your tenant id>` as well if you registered a single tenant app. The secret is stored
as a Container Apps secret, not in plain environment variables.

Open the URL on your phone, sign in, and run.

## How a run works

1. The page lists your OneDrive. Open the folder with the footage and tap Use this folder.
2. Choose a preset, copy or re-encode, handles, the name template, and whether to export immediately or
   stop for review.
3. The worker downloads the files to the mounted share, analyzes them, and either exports straight
   away or waits. Progress, the detected takes and the log update live on the job page.
4. Exported clips, `takes.csv` and `takes.json` are uploaded into the `Takes` folder. The job page
   links to it in OneDrive.
5. Review takes opens the same timeline page the local mode has, with the proxy video streamed from
   the server. Trim, split, merge, confirm or reject, then Export again.

Downloaded footage is deleted when a job finishes. Proxies and the project file are kept for the
retention period (`TakeSplitter__RetentionDays`, default 7) so review keeps working, then removed.

## Cost and sizing

| Item | Note |
|---|---|
| Container, 2 vCPU 4 GiB, always on | the main cost; scale to zero would kill running jobs |
| Azure Files, 512 GiB quota | billed for what is used; footage is only there during a job |
| Graph and OneDrive traffic | free |

A one hour 1080p recording takes roughly five to ten minutes to download, analyze and export in copy
mode. Re-encode mode is several times slower.

If cost matters more than convenience, scale the app to zero replicas between shoots:
`az containerapp update -n takesplitter -g takesplitter-rg --min-replicas 0` and back to 1 before a
run. With zero minimum replicas a job only runs while the page is open and polling.

## Known limits of this first version

- The platform replaces the container now and then (upgrades, node moves) and on every deploy. A run
  that was busy is marked **Interrupted** and resumes by itself: sign-in tokens are kept encrypted on the
  data share (`/data/tokens`, protected with the keys in `/data/keys`), so the run gets a fresh OneDrive
  token without you. If the token has expired, the run waits and continues the next time you open the
  app. Downloads and per-file analysis are cached on the share, so a resumed run picks up where it was.
  A failed or cancelled run has a **Resume** button that does the same by hand.
- One job runs at a time. Others queue.
- The app trusts the Container Apps ingress for HTTPS; do not expose port 8080 directly.

## Local development against a fake OneDrive

`tools/fake-graph/fake-graph.js` is a small Node server that imitates the Graph endpoints the app uses,
backed by a local folder. It lets you run the whole hosted flow without a Microsoft account:

```bash
samples/make-sample.sh samples/footage
node tools/fake-graph/fake-graph.js samples/onedrive 7071 &      # serves ./samples/onedrive as a drive
cp -r samples/footage samples/onedrive/Footage
TakeSplitter__DevAuth=true TakeSplitter__GraphBaseUrl=http://127.0.0.1:7071/v1.0 TakeSplitter__DataDir=/tmp/ts-data \
  dotnet run --project src/TakeSplitter.Web --urls http://127.0.0.1:5200
```

Open http://127.0.0.1:5200, you are signed in as a dev user, and "OneDrive" is the local folder.
