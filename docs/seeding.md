# Seeding an install

Everything a fresh install needs can be handed to it at start: accounts, deploy targets, api tokens,
store sources, settings, stacks and apps. Two ways in, one model behind both — a **seed file** for
anything structured, and **environment variables** for the short forms, because a compose file or an
Aspire AppHost passes env vars, not documents.

Seeding is **idempotent by name**. An account, target, token, source or stack that is already there
is left exactly as it is, so restarting with the same configuration changes nothing and adding one
entry adds exactly that one. The one exception is the value of an [external apps](#external-apps) token.

## The short forms

| Variable | Meaning |
| --- | --- |
| `ASPIREUI_USERS` | Accounts: `name:password[:permissions]`, `;`-separated |
| `ASPIREUI_TARGETS` | Deploy targets: `name=uri`, `;`-separated |
| `ASPIREUI_API_TOKENS` | Bearer tokens: `name:username:token`, `;`-separated |
| `ASPIREUI_EXTERNAL_APPS_TOKEN` | Token for [external apps](#external-apps), 32 characters or more |
| `ASPIREUI_EXTERNAL_APPS_PRIVATE_ORIGINS` | Private addresses the apps of that token may call, `;`-separated |
| `ASPIREUI_EXTERNAL_APPS_RUNTIME` | Container runtime external apps run with, e.g. `runsc` (gVisor) |
| `ASPIREUI_APP_SOURCES` | Store sources: `name=url`, `;`-separated |
| `ASPIREUI_SEED_APPS` | Apps from the catalog: `id[@source][=name]`, `,`/`;`-separated |
| `ASPIREUI_SEED_DIR` | Directories (or compose files) to import as stacks, `;`-separated |
| `ASPIREUI_SEED_GIT` | Repositories to import as stacks: `url[#branch][\|subdir]`, `;`-separated |
| `ASPIREUI_SEED_FILE` | A seed file, or a directory holding `aspireui.seed.json` |
| `ASPIREUI_SEED` | A whole seed document inline, as JSON — what the Aspire integration writes |
| `ASPIREUI_SEED_DEPLOY` | `true` = deploy the seeded stacks and apps once hosting is up |

The older `ASPIREUI_ADMIN_USERNAME` / `ASPIREUI_ADMIN_PASSWORD` (first admin, first run only),
`ASPIREUI_SEED_STACK_NAME` / `ASPIREUI_SEED_STACK_PROJECTS` and `ASPIREUI_SET_<Key>` all still work
and can be mixed with these.

### Users

```
ASPIREUI_USERS=boss:bosspassword:admin;ops:opspassword:operator;kim:kimpassword:deploy,files
```

The third field is `admin`, a preset (`all`, `operator`, `app-user`, `viewer`, `none`, `default`) or
a comma-separated list of [permission ids](users-and-permissions.md). Left out, the account gets the
default set (builder, install, configure). A password containing a colon needs the JSON form:

```
ASPIREUI_USERS=[{"username":"kim","password":"pa:ss","permissions":["files"],"viewModes":["simple"]}]
```

### Deploy targets

One URI per target — the scheme picks the kind:

```
ASPIREUI_TARGETS=nas=ssh://deploy@nas.local:22?key=/run/secrets/id_ed25519&publicHost=apps.example.com&default=true
ASPIREUI_TARGETS=box=tcp://10.0.0.5:2376?ca=/certs/ca.pem&cert=/certs/cert.pem&key=/certs/key.pem
ASPIREUI_TARGETS=cluster=k8s://prod-context?namespace=apps&expose=ingress&ingressHost={service}.example.com
```

| Scheme | Kind |
| --- | --- |
| `ssh://user@host:port` | Docker over SSH |
| `tcp://host:2376` | Docker over TCP (mTLS) |
| `k8s://context` | Kubernetes (Helm) |

Query keys: `key`, `passphrase`, `hostKey`, `ca`, `cert`, `kubeconfig`, `namespace`, `expose`,
`ingressHost`, `storageClass`, `publicHost`, `default`, `notes`. Every piece of key material is
either the text itself or **a path to a file holding it** — a mounted secret is the usual way in —
and it goes straight into the encrypted secret store, never into the target row.

### Api tokens

```
ASPIREUI_API_TOKENS=pipeline:ci:aspireui_the_value_your_ci_already_knows
```

The value is given rather than generated: a token nobody knows is no use to a pipeline. The user has
to exist (seed it in the same run) and the token inherits that user's permissions.

### External apps

```
ASPIREUI_EXTERNAL_APPS_TOKEN=a_long_random_value_of_32_characters_or_more
ASPIREUI_EXTERNAL_APPS_PRIVATE_ORIGINS=http://192.168.1.5:8080;https://nas.example.com
```

Another application can keep apps of its own on this install. This section is for its author and for the seed; what it means for
whoever runs AspireUI is in [External apps](external-apps.md), and an administrator can make tokens on that page too. Its token belongs to no user: it opens
`/api/external` and nothing else, and no session or api token of a user opens those routes. The variable
seeds one token named `external`; the seed file takes any number under `externalTokens`, each with its own
`limits`, `privateOrigins` and `target` (the name of a deploy target, this machine when left out).

A token that is there already keeps its limits, private origins and target. Its value is the exception to
the rule above: when it changes, the new value replaces the old one and the token keeps its apps. A token
somebody revoked stays revoked until its value changes. (Private origins are described
[below](#what-an-app-may-reach).) The seed changes only tokens it made itself: when
an administrator made one of the same name, that one stays as it is and the seed makes none next to it.

An entry that breaks a rule is left out, and the token does not work. The server's log names it and says why: it has no name or no value, the value
has fewer than 32 characters or is already the one of another token, a private origin is wrong, or a limit is below the least one
(0.01 CPUs, 6 MB of memory, 1 for the others, only `maxApps` may be 0). When a name comes twice, only the last entry counts.

The application sends the token in the header `X-AspireUI-Token`:

| Route | Answer |
| --- | --- |
| `GET /api/external/info` | The limits of the token, and `ready` with the `reason` when this host cannot run external apps |
| `GET /api/external/apps` | Its apps, with their environments and the state of their builds |
| `GET /api/external/apps/{externalId}` | One of them |
| `PUT /api/external/apps/{externalId}` | Creates or replaces an app: `{ "name", "owner", "labels", "keep" }`, where `keep` lists up to 10 revisions whose image stays |
| `DELETE /api/external/apps/{externalId}` | Removes it with its environments, their data, its images and its build cache; `204` also when it is gone already, `503` when the Docker host did not remove everything: the app is kept, delete it again later; `409` while it is being removed already. An app whose Docker host is not in AspireUI any more also answers `503` and goes on counting toward `maxApps`: only an administrator can remove it, and then only its records go. AspireUI refuses to remove a Docker host that still has external apps on it |
| `POST /api/external/apps/{externalId}/builds/{revision}` | Builds the ZIP archive in the body (`application/zip`); `202` with the build |
| `GET /api/external/apps/{externalId}/builds/{revision}` | State, error and log of a build; `?tail=100` for the last lines of the log only |
| `PUT /api/external/apps/{externalId}/environments/{live or preview}` | Runs a built revision there; `202` with the environment, which is `deploying` |
| `POST …/environments/{environment}/start`, `…/stop` | Starts (`202`) or stops (`200`) it |
| `GET …/environments/{environment}/logs?tail=200` | The last lines the app wrote, as text; 1 to 2,000 |
| Any method on `…/environments/{environment}/proxy/{path}` | Passes the request to the app and streams its answer back, see [below](#sending-requests-to-an-app) |
| `DELETE …/environments/{environment}?data=false` | Removes it. Its `/data` stays unless `data=true`; `204` also when it is gone already, `503` when the Docker host did not remove everything, `409` while the whole app is being removed |

`externalId` is the application's own id: up to 64 lower-case letters, digits and hyphens. `name` and
`owner` are required, and what a `PUT` leaves out is empty afterwards. Names, owners and labels are texts of up to 200 characters without
control characters and without invisible ones, such as marks for the direction of writing or the joiners in some emoji. Errors are `{ "code", "message" }`:
`external.unauthorized` (401), `external.not_found` (404), `external.limit` (409), `external.data_limit` (409,
[the app keeps too much](#the-data-limit)), `external.invalid` (422) and `external.not_ready` (503), on the proxy route also
`external.stopped` (409) and `external.no_answer` (502).

A token gets eight answers at a time. One more request at once is answered with `429`, the code `external.busy` and a `Retry-After`
in seconds, and nothing is done for it: send it again. An upload counts until it has arrived. The proxy route is not counted, so the
visitors of an app take no turn away from the application.

#### Builds

A `revision` is 64 hexadecimal digits in lower case, usually the SHA-256 of the sources. The archive holds a
`Dockerfile` in its root, and that is all of it AspireUI builds: a compose file, an AppHost or a script in it
is only a file for the `Dockerfile` to use. A revision is built once. Sent again it answers with the build
that is there, and a failed one is built anew. A build is `queued`, `running`, `succeeded` or `failed`. One
runs at a time on the whole install. The others wait, and the tokens take turns, each with its builds in order. A restart of AspireUI fails the running and
the waiting ones, and they have to be sent again.

When somebody has removed the image from the Docker host, the next deploy or start finds out: it ends with the reason
`The image is gone from the Docker host. Build it again.`, the build is `failed` from then on, and you send the same revision
once more.

| Limit | Value |
| --- | --- |
| Archive, packed and unpacked | `contextMb` of the token (50), 10,000 entries. No links, no `.git` folder, no names that leave the archive or are reserved on some system |
| Time | `buildMinutes` of the token (10), then the builder is killed |
| Image | `imageMb` of the token (1024). The only `VOLUME` it may declare is `/data` |
| Builder | 2 CPUs, 2 GB of memory, 2 GB of cache kept per app |
| Waiting | 3 unfinished builds per app. An upload that is still going on counts as one |
| Free space | At least 5 GB on the disks of the Docker host where images and volumes are, asked before a build and before a deploy. With less, or when the host cannot be asked, the answer is `503` and nothing is queued. It is asked again every ten seconds while a build runs: with less than that, or without an answer three times in a row, the build ends and is `failed` |
| Kept | The last 200 KB of a log; the images of the environments, of `keep` and of the three newest good builds |

Each build gets a BuildKit container of its own, and every app has its own cache. The builder sits in an
isolated Docker network whose only way out is a proxy, passed to the build as `HTTP_PROXY` and `HTTPS_PROXY`.
The proxy lets through HTTP to port 80, and with `CONNECT` whatever is spoken on port 443, to public
addresses. It refuses private, loopback, link-local, carrier-grade NAT and multicast addresses, IPv4 and IPv6,
and also a name that resolves to one. A tool that ignores these variables has no network. Base images come
from public registries only: the build does not get the registry sign-ins of the server. A `# syntax=` line
may name `docker/dockerfile` and no other image.

How far this holds: on Docker Desktop, builds that install packages worked, private addresses could not be
reached, no app saw the cache of another one, and the options a `Dockerfile` may not use were refused. Not
tried yet are a Linux server with a plain Docker Engine, a Docker host reached over SSH, a registry that asks
for a sign-in, and a build that runs out of its minutes. So do not build sources of people you do not trust
with it for now. The builder is started as a user without root rights and not as a privileged container,
it gets neither the Docker socket nor a folder of the host, and each step is meant to run in namespaces of its
own, which depends on what the Docker host allows. To be able to make these namespaces the builder does
without Docker's seccomp and AppArmor profiles, as BuildKit requires, so a hole in the kernel of the host is
what stands between a hostile `Dockerfile` and the host. For people you do not know, use a Docker host of its
own as the `target` of the token. Two more limits are worth knowing: what a step writes to the disk of the
Docker host while it runs has no limit of its own, the build only ends when less than 5 GB are free, and a
Docker host with a public address of its own can be reached at that address like any other.

The Docker host has to allow user namespaces to users without root rights. Debian does; on Ubuntu 24.04 or
newer set `kernel.apparmor_restrict_unprivileged_userns=0`. `GET /api/external/info` says so when it does not.

#### Running an app

```json
{ "revision": "9f86d081…", "port": 8080, "healthPath": "/health", "hosts": ["https://api.example.com"],
  "env": { "API_KEY": "…" }, "cpus": 0.25, "memoryMb": 256 }
```

`revision` and `port` are required, and a revision without a good build is refused. Anything else in the body is
refused too, not ignored.

| Field | Allowed |
| --- | --- |
| `port` | 1024 to 65535: where the app listens inside its container |
| `healthPath` | A path of up to 200 characters, without a query |
| `hosts` | Up to 50 origins such as `https://api.example.com`: lower case, no other port, no path, no address in numbers. Also private origins of the token, as they stand there |
| `env` | Up to 100 variables, each value up to 16,384 characters, the whole body up to 64 KB. The values are stored encrypted and never returned. `PORT` and `DATA_DIR` (`/data`) are set by AspireUI and cannot be sent |
| `cpus`, `memoryMb` | From 0.01 CPUs and 6 MB up to the limits of the token (0.5 and 512). More than the token allows becomes the limit of the token, as does a value left out; zero and less is refused |
| `dataMb` | From 1 MB up to the limit of the token (1024), which holds when it is left out. More than that is refused. See [below](#the-data-limit) for what happens to an app that keeps more |

The number of processes is always the one of the token (`pids`, 128). A container is made of one fixed template. The app
runs as a user of its own without root rights, whose number AspireUI chooses (from 2000000001 up, the same for `live` and `preview`), so the image must
not count on a certain user. It has no capability and no way to gain one. Its file system is read-only, except `/tmp`
(64 MB, in memory) and `/data`, a volume that belongs to that user and starts empty, whatever the image holds there. It is
attached to an isolated network of its own, together with a gateway, which is the only thing with a published port. The
app gets no folder and no device of the Docker host, no Docker socket and no swap. At most 10 MB of its log are kept.

An environment is `deploying`, `running`, `unhealthy`, `stopped` or `failed`. It is `running` once the health path answers with 2xx or
3xx within 60 seconds, asked through the gateway; without a path any answer of the app counts. Otherwise it is `failed`,
`reason` holds the last 20 lines of the log, and the version before it is started again with its own settings. With no
version before it, the app is stopped. While an environment is being changed, another deploy or start gets `409`; a stop
or a removal ends the deploy. What becomes of a deploy that a restart of AspireUI cuts off is [below](#after-a-restart-of-aspireui).

An app that was stopped with `stop` stays stopped, also after a restart of AspireUI, and deploying the same revision again does not start it:
that takes a start or another revision. `live` and `preview` have a `/data` of their own each. It survives deploys and the
removal of the environment, unless that is asked for with `data=true`, and goes when the whole app is deleted.

`ASPIREUI_EXTERNAL_APPS_RUNTIME` names another container runtime for the apps, such as gVisor's `runsc`, which puts a
kernel of its own between the app and the Docker host. The runtime has to be installed there. When it does not work,
`GET /api/external/info` says so, and nothing new is built or run.

##### What the state shows

Every ten seconds AspireUI asks each Docker host once what runs there and writes the answer down. A request for the state
reads what is written there and asks nobody, so it can be about ten seconds old.

| State | Seen by a look |
| --- | --- |
| `running` | Its containers run, and the app answered when it was last asked |
| `unhealthy` | It keeps restarting, a part of it is paused or does not run, or the app does not answer its health path. The last line of `reason` says which |
| `stopped` | None of its containers runs |

Whether the containers run is asked at every look. The app itself is asked through its gateway: once a minute while it is
well, at every look while it is not. `checkedAt` is the last time it answered.

A `failed` environment whose containers run and whose app answers becomes `running`, because that is what a visitor finds: the
version before the failed one serves. A `failed` environment that does not run stays `failed`.

The `reason` can hold two things. First comes what the last deploy, start or stop had to say, such as why a deploy failed. It stays
until the next deploy, start or stop, whatever is seen in between. After it, in a line of its own, comes what the last look found, such
as `It does not answer.`, and that goes when it is no longer so. So `running` with a `reason` means: it works, but the last deploy did not go as it should.

`revision` is the version that runs. After a deploy that a restart of AspireUI cut off that can be the new one or the one before,
so the look compares the image of the container with both:

- It is the new one and it answers: `revision` and `checkedAt` are its own, and the `reason` is `AspireUI was restarted during the
  deployment, but the version came up and answers.`
- It is the one before: `revision` says so, and the `reason` asks for another deploy.
- It is neither: `revision` is `null`. Deploy again to be sure.

When the Docker host does not answer, nothing is concluded from that: the state stays as it was last seen, and the last line of `reason` says
`Not asked since …` with the time of the last answer.

##### The data limit

The size of each `/data` is measured every five minutes while the app runs. An app that keeps more than its limit is
stopped, with the `reason` `The app keeps more than 1024 MB in /data.` A start is refused with `409`, the code
`external.data_limit` and the same sentence then, and so is a deploy with the same limit or a lower one, also of another
revision. It runs again after

- a deploy with a higher `dataMb`, as far as the token allows. When the revision is the one that was stopped, a start has
  to follow; or
- the removal of the environment with `data=true` and a new deploy. That deletes the data.

This is a look every five minutes and not a quota of the disk: an app that writes fast can pass the limit in between, and
fill the disk of the Docker host. Once less than 5 GB are free there, the look comes every minute. When files vanish while they are counted, what was counted still stops an app that is over
its limit. The total is close to a lower bound and not exact: a file that is renamed into another folder during the count
can be counted twice, so an app that rewrites large files near its limit can be stopped slightly early.

`/data` also has to be small enough to be counted: when it holds so many files, or folders so deep, that counting does not come to an
end within two minutes and 64 MB of memory, three times in a row, the app is stopped with the `reason` `Its /data holds too many files to be measured.`
A deploy in between does not begin the count anew. On a Docker host whose disk is busy counting takes longer, so an app with many
files can be stopped there although it would be counted in time elsewhere.
Everything above about an app over its limit holds for it as well, the code `external.data_limit` included.

When a size cannot be measured for another reason, such as a Docker host that does not answer or files that vanish all the time, the app goes on. After
three such measurements in a row the `note` of the environment says `Its data could not be measured since …`. A harmless app
below its limit gets the note too, so it is no alarm. The storage page shows it too, and the server's log has a line about it. The
note goes with the next measurement that succeeds. For apps you do not trust, use a Docker host of its own.

##### After a restart of AspireUI

Apps go on while AspireUI is restarted. Afterwards it starts what was wanted when it began and does not run any more, one
app after the other on each Docker host, also those of a revoked token. What stops running later is up to Docker, which restarts an app that ended by itself. Right before each start it asks that host whether the app still does not run; without
an answer it does not start it. A start that fails is tried again after 1, 2, 4 minutes and so on, up to once an hour. What
was stopped, by hand or for its data, is not started.

- When the app runs and only its gateway does not, the gateway is started and the app stays as it is.
- When a part of it is paused or Docker is restarting it, nothing is done. The `reason` says so, or the server's log when the
  environment is `failed`.
- A deploy that the restart cut off, and whose containers do not run, goes back to the version before it, if there is one, and if the
  new one was never seen to answer. The
  `reason` is then `A restart of AspireUI cut the deployment off. The version before it was started again. Deploy again for the
  new one.` Without a version before it the new one is started.

It also removes the containers and networks a removal left behind, ten minutes after the removal. It does so only for
environments it removed itself and has in its records as removed, and never with their data. Containers of external apps it
knows nothing of, such as those of another AspireUI on the same Docker host, are left alone and named in the server's log.

##### On the storage page

**Storage** lists the images, containers, volumes and networks of external apps under **Kept**, with the id of the app. They
cannot be selected there, and neither the automatic clean-up nor **Build cache** touches them: the builders of external apps
keep a cache of their own. That also holds for the data of an environment that was removed without `data=true`, and for what
belongs to an app this AspireUI does not know. Such volumes stay until the app is deleted, or until you
[remove them with Docker](external-apps.md#when-the-database-is-lost) yourself. The page is about the Docker host AspireUI runs on, not about other targets.

How far this section holds: all of it was tested against a stand-in for Docker and has not been run against a Docker
engine yet.

#### What an app may reach

The app has no network but the one it shares with its gateway. To the app, the names of its `hosts` are the gateway, and
the gateway lets out a connection to port 443 when all of this is true:

- It begins with a TLS greeting that names one of the `hosts`, exactly.
- The gateway finds an IPv4 address for that name.
- The address is a public one. Private, loopback, link-local (with the metadata service of the clouds), carrier-grade
  NAT, multicast, documentation and other reserved ranges are refused. The gateway connects to the very address it checked.

TLS stays between the app and the host: the gateway reads the name and nothing else. For the author of an app this means:

- No plain HTTP and no other port than 443, also not to a declared host.
- No connection to an address, and none to a name that was not declared. Such a name is not found.
- No greeting without a name. With Encrypted Client Hello the gateway decides by the outer name, the only one it can read:
  a declared one passes, any other is refused.
- No host that has IPv6 addresses only, and no DNS questions of the app's own.
- A connection that is silent for 10 minutes is closed.

**What the gateway cannot see** is what happens inside TLS. Many sites stand behind the same servers of one provider (a
shared CDN). Through a declared host on such a CDN an app can ask for another site there, by another `Host` header or by a
name hidden with Encrypted Client Hello. So a declared host on a shared CDN may open more than that one site.

Other apps, the Docker host at its private addresses and everything else in your network are out of reach. A Docker host
with a public address of its own can be reached there like any other, when a declared host leads to it.

**Private origins** are the exception for something in your own network. Only an operator can give them to a token, with
`privateOrigins` in the seed file or the variable above. An app reaches one only when its deploy lists it among its `hosts`,
written the same way, and then on the port it names and without the check of the address.

| Private origin | How the app reaches it |
| --- | --- |
| `https://nas.example.com`, `https://nas.example.com:8443` | By its name. Several can share a port |
| `http://nas.example.com:8080` | By its name. It needs a port that no other private origin of the token uses, and not 443 |
| `http://192.168.1.5:8080`, `https://192.168.1.5:8443` | At the host name `gateway`, here `http://gateway:8080`, because an address leads nowhere from inside the app. The same rule for the port |

Each is a scheme, a name with a dot in it or an IPv4 address, and a port, which `https` with a name can leave out. All in
lower case, without a path, a user or a wildcard. An entry of the seed with anything else is refused, and the server's log
names the origin. That holds for a token that is there already too: nothing of the entry counts then, also not a new value.
Behind an origin with `http`, or with an address, the gateway passes on whatever the app sends to that port, not only HTTP.
An administrator can also change them on the page **External apps**. When an origin is taken from a token, apps that run keep it until they are deployed or started again.

The gateway has a quarter of a CPU, 64 MB of memory and 512 connections, both directions together.

#### Sending requests to an app

When a token is revoked, new requests are refused at once. WebSockets and answers that are open go on until one side ends them, or the app is stopped.

The gateway publishes a port on the Docker host. It answers `403` to every request without the key of that environment,
which AspireUI made and never shows. The way in is the proxy route:

```
GET /api/external/apps/orders/environments/live/proxy/api/items?page=2
X-AspireUI-Token: …
Authorization: Bearer …
```

The app gets `GET /api/items?page=2`. Method, body and headers arrive as they were sent, `Host`, `Authorization` and
cookies among them; only `X-AspireUI-Token` is taken out. The path is not tidied up: `/..` and `%2F` arrive as they are and
never lead to another route of AspireUI. WebSockets work. Bodies are streamed, up to 2 GB for a request. A request or a WebSocket on
which nothing moves for 10 minutes is ended.

AspireUI does not log the addresses of these requests, because their queries can hold access tokens and sign-in codes. That
stays so when you lower the log level for everything, with `Logging__LogLevel__Default` or for one provider with
`Logging__Console__LogLevel__Default`. Only a level of `Information` or lower for a category that begins with `Yarp` or
`Microsoft.AspNetCore` writes them to the log, or one for a pattern with a `*` that covers what writes them and is longer than
these names, such as `*HttpForwarder`. So a lower default does not show you the messages of ASP.NET itself below
`Warning`: name its category for that, and expect the addresses. If the provider has a default of its own, name the category for
that provider, as in `Logging__Console__LogLevel__Microsoft.AspNetCore`. With `IncludeScopes` the path appears, without the query.

Everything the app answers carries `X-App-Answer: container`, whatever the app itself wrote there. The errors of AspireUI
never do:

| Answer | Meaning |
| --- | --- |
| `404` `external.not_found` | This token has no such app, or the app no such environment |
| `409` `external.stopped` | The environment is stopped |
| `502` `external.no_answer` | The app did not answer, for example because it is still starting |

Between AspireUI and a remote Docker host these requests travel over plain HTTP, with the key and the visitor's
`Authorization` in them. Use a network you trust for that.

How far this holds: the template of the app, its networks and the rules of its gateway were tried on Docker Desktop
(Docker Engine 28.5.1). A Linux server with a plain Docker Engine is still to come.

### Apps and stacks

```
ASPIREUI_SEED_APPS=vaultwarden,gitea=Code,metube@fgilde
ASPIREUI_SEED_DIR=/seed/edge;/seed/tools/docker-compose.yml
ASPIREUI_SEED_GIT=https://github.com/acme/app.git#main|deploy
ASPIREUI_SEED_DEPLOY=true
```

- **Apps** are catalog ids — the same apps the store lists, built the same way the install dialog
  would build them. `id=name` renames the stack.
- **Directories** are imported as a **copy**: the seed directory is never written to. A directory
  with an `aspireui-app.json` is read as a manifest, one with a compose file as compose, one with an
  AppHost project as an AppHost — whichever it holds.
- **Git** repositories are cloned and then imported the same way. `#branch` and `|subdir` are both
  optional.
- `ASPIREUI_SEED_DEPLOY=true` deploys what was seeded as soon as hosting is running. Anything that
  fails to deploy stays as a stack you can look at and start by hand.

## The seed file

```json
{
  "users": [
    { "username": "boss", "password": "bosspassword", "admin": true },
    { "username": "kim", "password": "kimpassword", "permissions": ["deploy", "configure", "files"],
      "viewModes": ["simple"], "mustChangePassword": true }
  ],
  "targets": [
    { "name": "nas", "kind": "ssh", "host": "nas.local", "user": "deploy",
      "key": "/run/secrets/id_ed25519", "publicHost": "apps.example.com", "default": true }
  ],
  "tokens": [{ "name": "pipeline", "username": "kim", "token": "aspireui_known_value" }],
  "externalTokens": [{ "name": "orders", "token": "a_long_random_value_of_32_characters_or_more",
      "limits": { "maxApps": 5, "memoryMb": 256 }, "privateOrigins": ["http://192.168.1.5:8080"], "target": "nas" }],
  "appSources": [{ "name": "acme", "url": "https://apps.acme.test/apps.json" }],
  "settings": { "PublicHost": "apps.example.com", "NpmEnabled": "true", "NpmBaseUrl": "http://npm:81" },
  "apps": [{ "id": "vaultwarden", "name": "Passwords", "deploy": true }],
  "stacks": [
    { "name": "Edge", "compose": "/seed/edge/docker-compose.yml" },
    { "name": "Tools", "path": "/seed/tools" },
    { "name": "App", "git": "https://github.com/acme/app.git", "branch": "main", "subdir": "deploy" },
    { "name": "Services", "projects": ["/src/Api/Api.csproj", "/src/Worker/Worker.csproj"] }
  ],
  "deploy": false
}
```

Point `ASPIREUI_SEED_FILE` at the file, or at a directory containing `aspireui.seed.json`. A file
that cannot be read is reported on stderr and the rest of the seed still runs — a typo in a seed
must not keep the server down.

`settings` takes the same keys as `ASPIREUI_SET_<Key>` and, like it, only fills in what is still
empty so a change made in the UI is not overwritten on the next restart.

The `Npm*` keys are the one set that does not stay in the settings table: they become the local
target's domain configuration (what **Settings → Hosting → Nginx Proxy Manager** edits). The same
rule applies — they take effect while nobody has set that up in the UI, and on every start with
`ASPIREUI_SET_FORCE=true`. Switching NPM off in the UI counts as set up; the seed does not switch it
back on.

## From Aspire

The [`Nextended.Aspire.Hosting.AspireUI`](https://www.nuget.org/packages/Nextended.Aspire.Hosting.AspireUI)
package writes all of this for you:

```csharp
builder.AddAspireUI("aspireui")
    .WithAdminUser("admin", "change-me")
    .WithUser("kim", "kimpassword", AspireUIPermissions.AppUser)
    .WithSshTarget("nas", "nas.local", "deploy", keyFile: "./keys/id_ed25519")
    .WithApps("vaultwarden", "gitea")
    .WithSeedFromDirectory("./seed")
    .WithAutoDeploy()
    // And the settings that used to need a trip through the UI:
    .WithSingleSignOn("https://id.example.com/realms/main", "aspireui", ssoSecret,
        adminGroup: "aspireui-admins")
    .WithS3Backups("aspireui-backups", accessKey, secretKey, endpoint: "https://minio.example.com")
    .WithAuditRetention(days: 90);
```

Two of those calls cover whole areas rather than one setting each:

| Call | What it writes |
| --- | --- |
| `.WithSettings(s => { s.PublicHost = "apps.example.com"; s.BackupIntervalHours = 12; })` | Every key from the table above, as typed properties instead of strings. Anything left null is not sent. |
| `.WithAssistant(endpoint, model, apiKey)` | The [assistant's](ai-chat.md) backend. `.WithOllamaAssistant(ollama, "llama3.2")` and `.WithLocalAiAssistant(…)` take a model server that lives in the same Aspire stack — AspireUI waits for it and reaches it over the container network, so no url has to be known in advance. `.WithCliAssistant("claude")` uses an agent CLI on the host instead. |

`.WithForcedSettings()` turns the fill-in-what-is-empty rule off and applies the settings on every
start, which also overwrites what somebody changed in the UI. Off by default for that reason.

The package's own reference, with every call and its overloads, is at
[fgilde.github.io/Nextended](https://fgilde.github.io/Nextended/projects/aspire-aspireui)
([Deutsch](https://fgilde.github.io/Nextended/de/projects/aspire-aspireui)).
