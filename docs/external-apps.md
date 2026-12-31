# External apps

An external app is a container that another application builds and runs on your Docker host, through AspireUI. You did
not install it and you do not configure it. An application you trust with this got a **token** from you, sends its
sources here, and AspireUI turns them into a container with tight limits.

Who decides what:

- **The application** decides what runs. It uploads, builds, deploys, starts and stops its own apps, and nobody else's.
- **AspireUI** holds the limits: what an app may use, whom it may talk to, and what happens when it takes too much.
- **You**, as an administrator, hand out the tokens, see every app, and can stop or remove any of them, as long as its Docker host is [in AspireUI](#when-the-docker-host-is-gone).

External apps are not stacks. They do not show up on the overview or under **Hosting**, and there is no editor, terminal or
file browser for them. The page for them is **External apps** in the account menu. It needs the role admin; no
[permission](users-and-permissions.md) opens it.

<div class="img-compare"><img src="screenshots/external-apps-github-dark.png" alt="The page External apps with a table of two tokens and a table of three apps: one running with a failed preview, one unhealthy, one stopped for its data limit" data-label="GitHub Dark"><img src="screenshots/external-apps-blazor.png" alt="The same page in the light theme Blazor" data-label="Blazor"></div>

What the application sends and gets back is in [Seeding an install](seeding.md#external-apps), written for its author.

## Before the first token: can the host do it?

At the bottom of the page you pick a Docker host and press **Check**. AspireUI starts a few small containers there, in a network
of their own, looks whether they really are cut off, and removes them. There are three answers:

- **qualifies**: apps can be built and run there.
- **does not qualify**, with the reason. Update what it names and check again.
- **could not be checked to the end**: Docker did not answer, or something the check needs is missing. The reason says what.

Without a yes nothing is built or started on that host. AspireUI also checks by itself before a deploy or a build, and an answer counts for an hour. So
after you change something on the host, press **Check**. What it needs:

| Needed | Why |
| --- | --- |
| Docker Engine 28 or newer | Isolated networks: a container in one cannot reach the Docker host through it. The check tries this and does not go by the version number |
| Docker Compose 2.23.1 or newer | The configuration of the gateway is written into the compose file. Older versions cannot do that |
| Docker Buildx | Builds the images |
| Docker's default network `bridge` | The way out for the proxy of a build. It is there unless the daemon was told `"bridge": "none"` |
| Docker Engine as root, without `userns-remap` | Each app runs as a user with a very high number. A rootless Docker, and one with `userns-remap`, has only some 65,000 of them |
| User namespaces for users without root rights | The builder runs without root rights. On Ubuntu 24.04 or newer: `sysctl kernel.apparmor_restrict_unprivileged_userns=0` |

The host has to be this machine, one over SSH or one over TCP. Kubernetes and cloud targets cannot run external apps.

## The addresses of the networks

Docker gives away only about thirty networks by itself, and everything on the host shares them. So external apps take none of those. Each of their networks
gets eight addresses out of `198.18.0.0/15`: two networks for each environment, and one for a build or a check while it runs. That is enough for more than
8,000 environments. AspireUI keeps count over all Docker hosts, and what a removed environment had is free again.

The range is meant for tests of network devices, so hardly any network uses it. Give external apps another one when

- something in your network has addresses in it, which some VPN and proxy tools hand out on the Docker host,
- the reason of a failed deploy or build says `The Docker host has no free network addresses for this app.`, or
- **Check** says `No network addresses are free to check the Docker host with.`

Set `ASPIREUI_EXTERNAL_APPS_NETWORKS=10.200.0.0/16` for AspireUI, for example, and restart it. The range has to be inside `10.0.0.0/8`,
`100.64.0.0/10` or `198.18.0.0/15`, and at least a `/27`, which is enough for one environment only. With `preview` beside `live` take a `/26` or a larger one: the check of the Docker host and each build need free addresses too. AspireUI takes one inside `172.16.0.0/12` or `192.168.0.0/16`
too, but stay out of these two: Docker's own networks get their addresses there, and external apps would take them away from everything else on the host. Choose one that
nothing on the Docker hosts talks to: an address in it that a private origin or the Docker host itself needs would not be reached any more. With a range
that cannot be used no Docker host qualifies, and **Check** says why. An app that runs keeps its addresses until its next deploy or start, which takes it
down for a moment longer than usual. When a range in use on the host overlaps, AspireUI leaves that part out by itself.

## Tokens

**New token** asks for a name (the application it is for), the Docker host its apps run on, the limits and the private origins.
Then it shows the token, **once**. AspireUI keeps only a hash of it, so copy it into the application's settings before you
close the dialog. If it is lost, revoke it and make a new one. The new one does not get the apps of the old one.

A token can also come from the [seed](seeding.md#external-apps). Then you know its value already, and changing the value there keeps
the apps.

### Limits

Every limit but the number of apps counts for each single app, not for all of them together, and mostly for `live` and `preview` separately. So 20 apps with
512 MB can ask for 20 GB when all of them have a preview.

| Limit | Default | Holds for |
| --- | --- | --- |
| Apps | 20 | The token |
| CPUs, memory, processes | 0.5, 512 MB, 128 | Each environment (`live` and `preview`) |
| Data | 1024 MB | `/data` of each environment |
| Upload, image, time | 50 MB, 1024 MB, 10 minutes | Each build |

You can change them later. **Lower limits count from the next deploy or start** of an app, or from its next build; what runs now
keeps what it has. The data limit is the exception. It is compared at every measurement, so when you lower it, an app that
keeps more is stopped within about five minutes.

### Private origins

An app reaches nothing in your own network. If it has to, for example to talk to an API on your NAS, add the address to the token as a private
origin, such as `http://192.168.1.5:8080`. An app of that token gets there only if its deploy asks for this address too. Take care with it:
whatever listens at that address now has a stranger's code as a visitor. The [exact rules](seeding.md#what-an-app-may-reach) are with the
description of the network. When you take an origin away, an app that runs keeps it until it is deployed or started again.

### Revoking

A revoked token locks the application out at once. **Its apps go on running**, but nobody reaches them through AspireUI any
more, because every request to an app passes with that token. What is open at that moment, a WebSocket or a long download, goes on until one side ends it; stop
the app to end it now. The token and its apps stay on the page, marked **Revoked**. You can stop and
remove them there, and you are the only one who can. Nobody can start them again there, but AspireUI does it by itself when it was restarted and an app
that should run does not; one that you stopped stays stopped. The token leaves the page with its last app.

Revoking cannot be undone on the page. So if you only want an app to stop, stop the app.

## What you can do to an app

- **Logs**: the last 200 lines the app wrote.
- **Stop**: the app stays stopped, also after a restart of AspireUI. The application can start or deploy it again, and it may do
  that right away. If it must not, revoke its token first. An app that was ended with Docker itself is **stopped** too, but AspireUI
  starts it again the next time AspireUI starts. The row says so, and **Stop** prevents it.
- **Start**: as if the application had started it. An app that was stopped for its data is refused, with the reason. Its port on the
  Docker host stays its own while it is stopped, and no stack gets it. If something else on that host has taken it meanwhile, the app gets
  another one, and the address in the table changes.
- **Remove**: takes the whole app away, `live` and `preview`, with its images and builds. The data stays unless you tick
  **Delete its data too**, and then it is gone for good; AspireUI keeps no copy. Data that stayed is not picked up again, also
  when the application deploys the same app once more. The dialog names the volumes, so you can fetch something out of them with Docker.

The owner in the table is a text the application sent. AspireUI does not check it.

### When the Docker host is gone

AspireUI does not let you remove a Docker host while external apps are on it, nor destroy its machine or give its entry another
address. That also holds for a host that only got a new address; everything else about the entry can be changed. If the entry of a host is missing all the same, for
example because an older database was restored, its apps can be neither stopped nor started here. **Remove** then drops the records only and
frees the place of the app under its token. The containers, networks, images and data stay on that host and have to be removed there; the
dialog shows the names of their Compose projects. AspireUI does not touch them any more, also when you add the host again.

A token without apps does not keep its host. Once the host is removed, the token shows it as **gone** and can do nothing: revoke it
and make a new one.

## What a state means

| State | Meaning |
| --- | --- |
| `deploying` | It is being started, or a new version is |
| `running` | Its containers run and the app answers. With a reason beside it, the last deploy failed or was cut off; the version in the table is the one that runs |
| `unhealthy` | It keeps restarting, a part of it is paused or missing, or it does not answer |
| `stopped` | None of its containers runs |
| `failed` | It did not come up. The reason has the end of its log |

The reason of a failed deploy stays until the next deploy, start or stop. What AspireUI finds in between, for example that the app does not answer, stands
below it. The version is **unknown** when a deploy was cut off and what runs is neither the new version nor the one before; the
application has to deploy again then.

AspireUI looks every ten seconds. Two notes can appear beside a state:

- **Not asked since …** means that the Docker host does not answer. The state is the last one seen. Nothing is stopped or
  started on the strength of it. Look after the host.
- **Its data could not be measured since …** is explained in the next section.

## The data limit

Docker has no limit for a volume, so AspireUI measures. Every five minutes it counts what each running app keeps in `/data`, and stops an app that is over
its limit. The page then says `The app keeps more than 1024 MB in /data.` It does not run again until one of these happens:

- You raise the data limit of the token, and the application deploys the app again and starts it. If it asks for a data limit of its
  own, that has to be higher too.
- The application removes the environment with its data and deploys it anew.

Things to know about it:

- An app that writes fast can fill the disk between two measurements. They come every minute instead of every five once the host has less than 5 GB free. If that would hurt, give external apps a Docker host, or at least a disk, of their own.
- The number is close to a lower bound, not exact. When files vanish during the count, the part that was counted still
  stops an app that is over its limit. A file renamed into another folder meanwhile can be counted twice, so an
  app that rewrites large files near its limit can be stopped slightly early.
- An app can keep so many files, or folders so deep, that nobody can count them within two minutes and 64 MB of memory. After the third time in
  a row it is stopped too, and the page says `Its /data holds too many files to be measured.` It comes back the same way as one that is over its limit.
  A deploy in between does not begin the count anew. On a host whose disk is busy the two minutes pass sooner: something else that keeps the disk
  busy for long can get an app with many files stopped, although its files alone would have been counted in time.
  Its measurement does not hold up those of the other apps by more than ten seconds.
- After three measurements in a row that failed for another reason, the note **Its data could not be measured since …** appears, and the app goes on.
  Mostly this is harmless: an app below its limit that creates and deletes files all the time gets the note, and so does every app on a
  Docker host that does not answer. To be sure, ask Docker yourself: `docker system df --verbose` lists the size of each volume.

## How well an app is locked in

Each environment is a container made from one fixed template. An upload cannot change it; a compose file in it is ignored.

- It runs as a user of its own without root rights, a number from 2000000001 up that no other app gets, without any capability and without a way to gain one.
  Only after you restored an older database can a number be given out a second time, while the app that had it still runs.
- Its file system is read-only. It can write to `/data` and to 64 MB of `/tmp` in memory.
- It has the CPUs, memory and processes of its limits, and no swap.
- It gets no Docker socket, no folder and no device of the host.
- It is alone in an isolated network with a **gateway**, a small container that belongs to it. Other apps, the Docker host at its private
  addresses and your network are out of reach.
- The gateway lets out only encrypted connections to port 443 of the hosts the deploy named, and only when they lead to a public
  address. The private origins above are the exception. If your own network uses public addresses inside, name them in
  `ASPIREUI_EXTERNAL_APPS_REFUSED=203.0.112.0/22;2001:db8:1::/48`, and neither an app, from its next deploy or start, nor a build gets there.
  When AspireUI cannot read that setting, no Docker host qualifies.
- From outside, the gateway answers only requests with a key that AspireUI alone knows.

And what this does **not** hold:

- **The kernel is shared.** Containers are not virtual machines. Somebody with an exploit for the Linux kernel of your host gets
  out. For code you do not trust, use a Docker host of its own, in a virtual machine for example. Or put a second kernel in between:
  install [gVisor](https://gvisor.dev) on the Docker host and set `ASPIREUI_EXTERNAL_APPS_RUNTIME=runsc` for AspireUI. All external apps then run
  with it, from their next deploy or start. **Check** tells you whether it works.
- **The builder is held less tightly than the apps.** It has no root rights on the host, no Docker socket and no way out but a proxy to public
  addresses. But BuildKit without root rights needs Docker's seccomp and AppArmor profiles switched off, so there is less
  between a hostile `Dockerfile` and the kernel. gVisor does not cover it.
- **The gateway reads the name of a host and nothing behind it.** Many sites share the servers of one provider (a CDN). An app that may
  talk to one of them may be able to reach another one there. With Encrypted Client Hello the gateway sees only the outer name.
- **The image can bring labels and variables with it.** Docker gives them to the container. Tools on the same Docker host that act on them, such as
  Traefik, Watchtower or a proxy that reads `VIRTUAL_HOST`, would follow a stranger's settings. Do not run them there, or tell them to leave out
  containers with the label `aspireui.external`.
- **A Docker host with a public address** can be reached at it like any other server, if a host the app named leads there.

The isolated networks, the template of the apps with its gateway and its data limit, and the builder were tried on Docker Desktop only (Docker
Engine 28.5.1 with Docker Compose 2.40.3; the networks and the template also with 2.32.4). On a Linux server with a plain Docker Engine nobody
has tried them yet. Run only code of people you trust.

## After a restart of AspireUI

The apps do not notice it; they are containers of their own. Afterwards AspireUI starts what should run and does not, one app after the
other. It leaves alone what you or the application stopped, what was stopped for its data, and what is paused. A deploy that was cut off
goes back to the version before it, if there was one, and the reason says so.

## When the database is lost

AspireUI knows its external apps from its database. Without it the containers go on, but AspireUI does not know them any more. It does
not touch them, because they could belong to another AspireUI on the same host. The server's log names them, and **Storage** lists them
under **Kept**. Restore the database from a backup if you have one.

If you have none, the application has to deploy its apps again. They become new apps with empty data. You remove the old ones by hand, on
the Docker host. First see what is there:

```bash
docker ps --all --filter label=aspireui.external --format '{{.Label "aspireui.external"}}  {{.Names}}  {{.Status}}'
```

The first column is the id of the app, 32 letters and digits. For each app that is to go:

```bash
ID=put_the_id_here
docker rm --force $(docker ps --all --quiet --filter label=aspireui.external=$ID)
docker network rm $(docker network ls --quiet --filter label=aspireui.external=$ID)
docker image rm --force $(docker image ls --quiet --filter label=aspireui.external=$ID)
docker volume rm --force ax${ID:0:12}-cache
```

Docker says that an argument is missing when there is nothing of a kind. The data is still there after this. Copy out
what you need, then remove it for good:

```bash
docker volume rm ax${ID:0:12}-live_data ax${ID:0:12}-preview_data
```

Take the ids from the list and do not filter by the label alone: that would also hit the apps of another AspireUI, and the new ones.
