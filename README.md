# Jfri: Just F*ing Run It

Point Jfri at a repository, or tick several from your GitHub list. It works out what each app is
and what it needs in production, shows what it costs at several hosting providers, and deploys it
with one click: a hardened server, HTTPS, load-balanced and autoscaled web replicas, a private
database with backups, persistent storage and CI/CD. A checklist shows each step while it runs.

Docker and Kubernetes made deployments portable, not easy. Most web apps already say what they
need: `composer.json`, a `.csproj`, `package.json`, `.env.example`, migrations folders. The
production-grade answers are well established too. Jfri connects the two.

## What it does

1. **Analyze** one repository or several at once: paste URLs (one per line) or connect a GitHub
   token and tick repositories from your list. Adding a repository that's already there opens it
   instead of adding it twice. Analysis is static reads only; nothing from the repo is ever executed.
   It finds the stack, runtime version, web entry point, database, cache, queue worker,
   scheduler, migrations, health check, persistent directories and settings. Every finding
   carries its evidence and a confidence. An existing `Dockerfile` always wins over inference.
   When Jfri can't recognise an app, it says what it saw instead of guessing.
2. **Plan** a production deployment you can review and adjust: **how much infrastructure** (a
   slider from one small server to three behind a load balancer), domain, database disk,
   extra environment and **secret settings** (API keys and the like; Jfri suggests the
   ones your app reads but nobody set).
3. **Estimate** the monthly cost on Hetzner Cloud, DigitalOcean, Vultr and Akamai (Linode).
   Vultr and Linode prices are live from their public APIs. Hetzner and DigitalOcean are live
   once you add a token, and otherwise come from a dated catalog.
4. **Deploy**: create a server through the provider's API (or use your own over SSH), harden
   it, build the image on it, run migrations, roll out, and check it answers over HTTPS (a
   certificate that isn't trusted yet is reported as a warning). The deployment page ticks off each step as it happens; the full log is a
   click away. Deploys are idempotent: an app that has a server always deploys there (a double
   click, a retry or a second tab never buys another one), and later apps are offered the servers
   they can share before any new purchase.
5. **Keep deploying**: a generated GitHub Actions workflow runs your tests, then triggers Jfri
   through an HMAC-signed webhook. A plain GitHub push webhook works too.
6. **Roll back or take down**: put an earlier build back in seconds (the server keeps the last
   three, and each comes back with the settings it was released with; database migrations aren't
   undone). Taking an app down deletes its containers, database and volumes from the server,
   keeps the nightly backups in `/var/lib/jfri/backups/<app>`, and asks you to type the app's
   name first. A deployed app has to be taken down before Jfri will forget it, so nothing keeps
   running on a server without Jfri knowing.

### Stacks

| Stack | Recognised |
|---|---|
| PHP | Laravel (worker, Horizon, scheduler, Vite, storage), Symfony, WordPress, plain PHP |
| .NET | ASP.NET Core (Web SDK project in a solution, EF Core providers via project references) |
| Node.js | Next.js, Nuxt, SvelteKit, Remix/React Router, NestJS, Express, Fastify, Hono, Vite SPAs |
| Python | Django (+ Celery), Flask, FastAPI with pip, Poetry, uv or Pipenv |
| Others | Rails, Go, Spring Boot, static sites, anything with a Dockerfile |

Databases: PostgreSQL, MySQL, MariaDB, MongoDB, SQL Server, SQLite. Caches: Redis (run as Valkey).

### Levels: from one small server to high availability

A slider on each app's page picks how much infrastructure it runs on. Jfri shows the cheapest
monthly price at each level for that app and recommends one:
- off-machine backups for apps that keep data;
- the smallest setup for apps that don't;
- a higher level whenever it costs no more (a Kubernetes server Jfri already runs can take the
  app for nothing extra).

New apps start at the recommended level.

- **Lowest cost**: one small server running Docker Compose, sized for what the app uses at rest
  (swap covers spikes and builds). About $5/month for a static site, $10 for Laravel with MySQL
  and Valkey (Dec 2026 prices).
- **Backed up**: the same, plus the provider's whole-server backups (about 20% more).
- **Resilient**: one server running Kubernetes, with replicas, rolling deploys, autoscaling and
  self-healing. Other apps can share it.
- **High availability** (beta): three servers behind the provider's load balancer.

A deployed app moves between Lowest cost and Backed up in place: the next deploy turns the
provider's backups on. Moving back down leaves them on, and billed: switching them off at the
provider deletes the existing copies, so Jfri leaves that to you. Other moves need a new setup, and Jfri doesn't carry data between
setups yet. It asks you to take the app down first, which deletes its database (the nightly dumps
are kept).

### What "production-grade" means here

- Multi-stage images on official runtime images, matching the version the repo asks for,
  running as a **non-root** user.
- **Databases are private**: no public port, a generated password (kept stable across deploys),
  data on a persistent volume, nightly dumps with retention, and optional provider snapshots.
- **Secrets** are generated with a CSPRNG and only reach the server inside 0600 files or
  Kubernetes Secrets (k3s with secrets encryption at rest), like the secret settings you add.
  They're scrubbed from logs. One
  exception: the cache password is passed to `valkey-server` as an argument, so root on the
  server can see it in the process list.
- **Release step**: migrations run once per deploy before new code takes traffic.
- **HTTPS** from the first deploy (Let's Encrypt via Traefik or Caddy). The address is
  `<app>.<ip>.sslip.io` until you point a domain at the server.
- **Servers are hardened**: a firewall allowing only 22/80/443, unattended security upgrades,
  fail2ban, swap on small machines and rotated container logs.
- **Kubernetes** (single-node k3s, the Resilient level): two load-balanced web replicas that autoscale
  on CPU (up to four), rolling updates with connection draining, probes, resource limits,
  a disruption budget, Pod Security admission, default-deny network policies.
  Several apps can share a server. It is still one server: replicas survive crashes and deploys,
  not the loss of the machine (provider backups cover that).
- **Three servers behind a load balancer** (beta, DigitalOcean and Hetzner Cloud; the High
  availability level), so the app survives losing a server:
  - Jfri buys three servers and the provider's load balancer (TCP 80/443, health-checked).
  - Every server runs the k3s control plane (embedded etcd), Traefik and app replicas spread one
    per server.
  - Longhorn keeps three copies of the database and every volume, and moves pods off a failed
    server after 30 seconds.
  - cert-manager holds the certificates, so any server can serve HTTPS.
  - Traffic between servers is WireGuard-encrypted, with each firewall open only to the other two.
  - Images are built once and shared by k3s' embedded registry mirror.
  - Each server is sized to carry the app while another is down.
  - SQLite apps stay on one server.
- **Docker Compose** (the Lowest cost and Backed up levels) is the lighter setup for small
  servers, one app per server (its Caddy owns ports 80 and 443).

## Run it

```sh
# With Docker, behind Caddy for HTTPS:
JFRI_DOMAIN=jfri.example.com docker compose up -d
docker compose logs jfri | grep "setup token"

# Or from source (.NET 10 SDK, git and OpenSSH client required):
dotnet run --project src/Jfri.Web        # http://localhost:5180
```

On first start Jfri prints a one-time **setup token** (also written to `setup-token` in its
data directory). Creating the admin account requires it, so nobody else can claim a fresh instance.

Configuration:

| Setting | Default |
|---|---|
| `JFRI_DATA_DIR` | `~/.local/share/jfri` (`/data` in the container) |
| `JFRI_TRUST_PROXY` | `false`; set `true` behind a reverse proxy |
| `ASPNETCORE_URLS` | `http://localhost:5180` |

The data directory holds the SQLite database, the Data Protection key ring that encrypts
stored tokens and keys, repository checkouts and deployment logs. Back it up, and protect it
like a password store.

## CLI

```sh
dotnet run --project src/Jfri.Cli -- analyze  ../my-app
dotnet run --project src/Jfri.Cli -- plan     ../my-app --tier lowest --out ./jfri-out
dotnet run --project src/Jfri.Cli -- estimate ../my-app
```

`--tier` takes `lowest`, `backed-up`, `resilient` (the default) or `ha`. `estimate` also lists the
cheapest price at each level and the one Jfri recommends.

`plan --out` writes the Dockerfile, Kubernetes or Compose files and CI workflow, with secret
placeholders, so you can commit or run them without Jfri.

## Security model

- A single admin account (PBKDF2 hashes via ASP.NET Core Identity's hasher), rate-limited
  sign-in, SameSite=Strict cookies, antiforgery tokens on every form, and a strict CSP with no
  inline script.
- Provider tokens, the GitHub token (used only to list and clone repositories), SSH private
  keys, git tokens, generated app secrets and your secret settings are encrypted at rest with
  ASP.NET Core Data Protection. None of them are rendered back.
- Repositories: https URLs only, with no credentials in the URL. The token travels as an
  HTTP header through git's environment config. Clones are shallow, with submodules, hooks and
  symlinks disabled and a size cap. The analyzer never follows symlinks.
- SSH: one ed25519 key per server. The host key is pinned on first connect and verified
  strictly afterwards. Scripts go over stdin; non-root users run them through `sudo -n`.
- Webhooks: HMAC-SHA256 (`X-Hub-Signature-256`), compared in constant time.

## Development

```sh
dotnet build Jfri.slnx
dotnet test Jfri.slnx
dotnet tool restore && dotnet ef migrations add <Name> -p src/Jfri.Web -o Data/Migrations
```

| Project | Purpose |
|---|---|
| `src/Jfri.Core` | Analyzer, planner, generators, pricing, providers, SSH executor. No web dependencies. |
| `src/Jfri.Web` | ASP.NET Core Razor Pages UI, EF Core (SQLite), deployment worker, webhooks. |
| `src/Jfri.Cli` | `jfri analyze / plan / estimate`. |
| `tests/` | Fixture repositories per stack, generator, pricing, provider, executor and web tests. |

Adding a stack means adding an `IStackDetector` in `src/Jfri.Core/Analysis/Detectors`, a
Dockerfile recipe in `DockerfileGenerator` and a fixture repository with tests.

## Status

Jfri is an experiment.

- **Covered by tests:**
  - analysis on fixture repos for each stack
  - planning
  - generated artifacts (YAML parsed, shell checked with `bash -n` and against fake
    `docker`/`k3s` commands, Compose checked with `docker compose config`, including that
    awkward values reach the containers unchanged)
  - Kubernetes manifests for every fixture validated in CI against the Kubernetes 1.33 API
    schemas with `kubeconform -strict` (Traefik's CRDs from the CRDs catalog)
  - cost estimates
  - deployment step order against a fake server

  The web UI has been run against real public repositories, with live Vultr and Linode prices.
  The GitHub repository list is tested against recorded API responses only.
- **Not yet verified:**
  - **Provider clients:** tested only against hand-written responses. Hetzner's request
    shape matches its published OpenAPI spec, and DigitalOcean's Ubuntu image slug
    (`ubuntu-24-04-x64`) matches its image docs. The Vultr, Linode and DigitalOcean create
    requests haven't been checked against a real account.
  - **Real deployments:** no deploy has run against a real server yet. The first deploys are
    beta, so watch the log.
  - **Rollback and take-down scripts:** checked with `bash -n` and against fake `k3s`/`docker`
    commands only.
  - **Autoscaling and connection draining:** the manifests pass schema validation but haven't
    run on a cluster yet. They need k3s' bundled metrics-server and Kubernetes 1.30 or later
    (`preStop.sleep`), so a server that already runs an older k3s needs upgrading first.
  - **Turning provider backups on for an existing server:** the endpoints come from the providers' API specs
    (Hetzner, DigitalOcean, Linode) and docs (Vultr), and are tested against fakes only.
  - **Three-server clusters:** the manifests and add-ons pass schema validation (in CI too),
    the bootstrap scripts pass `bash -n`, and provisioning, the load balancer calls (DigitalOcean,
    Hetzner) and the engine's cluster steps are tested against fakes. No cluster has been built on
    a real account yet. In particular, sharing images through k3s' embedded registry mirror and
    Longhorn's failover timing haven't been observed.

Ideas for later:

- moving a deployed app to another level with its data (dump, new setup, restore)
- several Lowest cost apps sharing one small server behind a shared proxy
- clusters on Vultr and Linode, and keeping the client's IP through the load balancer (proxy protocol)
- managed databases (DigitalOcean, etc.)
- off-server backups to S3-compatible storage
- preview environments per pull request
- GitLab/Bitbucket OAuth

## License

MIT
