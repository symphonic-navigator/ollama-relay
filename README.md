# ollama-relay

Share the Ollama (or LM Studio's llmster) in your homelab with a few friends, without opening a port at home and
without a VPN.

`ollama-relay` is a small relay on a public VPS. Inference nodes next to Ollama or llmster dial **out** to the relay
over a WebSocket. Friends talk to the relay with any Ollama or OpenAI client and an API key. You decide who
may use which model on which node, and you see load and usage.

```
 clients (Open WebUI, Hermes Agent, curl …)
        |  HTTPS, Authorization: Bearer orl_…
        v
 +------------------------------+        +---------+
 | relay  (VPS, behind Traefik) |------->| MongoDB |
 |  - web UI + management API   |        +---------+
 |  - inference API, 2 dialects |
 |  - node hub (WebSocket)      |
 +------------------------------+
        ^  WSS, dialed by the node, Authorization: Bearer orn_…
        |
 +------------------------------+
 | node agent (homelab)         |----> Ollama on 127.0.0.1:11434
 +------------------------------+      or llmster on 127.0.0.1:1234
```

This is a homelab tool for a handful of people, not a product. It aims to be simple wherever that does not
cost security.

## What it does

- **Nodes dial out.** No inbound port, no VPN. A node reconnects on its own with backoff.
- **Default deny.** A node reports its local models; nothing is usable until the admin *publishes* it under
  a short alias (`hf.co/someone/Long-Name-GGUF:Q4_K_M` becomes `lit-writer`) and *grants* it to users.
  The same alias on several nodes forms a pool the relay routes across.
- **Both dialects.** Ollama native (`/api/*`) and OpenAI compatible (`/v1/*`), streaming included.
  Clients only ever see aliases.
- **Ollama or llmster per node.** A node serves either Ollama or llmster, LM Studio's headless daemon. An
  llmster node emulates Ollama's native API, so clients cannot tell the two apart and one alias can pool nodes
  of both kinds. See [llmster nodes](#llmster-nodes).
- **Invite only.** The admin creates invite links; users pick their own username and password and create
  as many API keys as they like. An invite can carry a label (who it is for, admins only), the aliases the
  new account is granted on sign-up, and an optional invite password.
- **Load and usage.** Live view of nodes, loaded models and running streams; usage per user, model and node
  over time. Metadata only.
- **No content, structurally.** Prompts and completions exist only in memory while a call runs. They are
  never logged, stored or put in an error report. A test pushes a canary string through every path and
  checks every log line and every database document for it.
- **Two allowlists.** The relay exposes only inference endpoints, and the node agent has its own allowlist.
  Even a compromised relay cannot make a node pull, delete or create models, or talk to another host.

Not included, on purpose: a chat UI (use Open WebUI or whatever you like), quotas or billing, model
management through the relay, public signup, e-mail, high availability.

## Repository layout

```
relay/backend/    ASP.NET Core relay (C#, .NET 10)
relay/frontend/   React + Vite + Tailwind SPA, served by the relay
relay/Dockerfile  one image: backend plus built frontend
node/             headless node agent (.NET worker) + Dockerfile
shared/           wire protocol library used by relay and node
tests/            unit tests and integration tests (relay + node + fake Ollama / llmster + MongoDB)
deploy/           compose files, .env examples and a Podman Quadlet unit for relay and node
docs/             PROTOCOL.md (relay ⇄ node wire protocol), project-brief.md (original design brief)
```

## Deploying the relay (VPS, Docker Compose, Traefik)

The relay runs as one container plus MongoDB. TLS terminates at Traefik. `deploy/relay/compose.yaml` works
as a plain compose project and as a [Komodo](https://komo.do) stack.

1. Copy `deploy/relay/compose.yaml` and `deploy/relay/.env.example` to the VPS, rename the example to `.env`
   (in Komodo: paste it into the stack's environment) and fill it in:

   | Variable | Meaning |
   |---|---|
   | `RELAY_HOST` | Public host name, used in the Traefik rule. |
   | `TRAEFIK_NETWORK`, `TRAEFIK_ENTRYPOINT`, `TRAEFIK_CERTRESOLVER` | Your Traefik setup. Defaults: `traefik`, `websecure`, `letsencrypt`. |
   | `MONGO_ROOT_USERNAME`, `MONGO_ROOT_PASSWORD` | MongoDB root account, created on first start. |
   | `MONGO_URL` | Connection string for the relay, with the same credentials. |
   | `PUBLIC_BASE_URL` | `https://relay.example.net`. Used in invite links and the "how to connect" box. |
   | `JWT_SIGNING_KEY` | At least 32 characters: `openssl rand -base64 48`. |
   | `ADMIN_USERNAME`, `ADMIN_INITIAL_PASSWORD` | First admin, created only if no admin exists. A password change is forced at first login. |
   | `TRUST_FORWARDED_HEADERS` | `true` behind Traefik, so failed logins are logged with the real client IP. |

   Optional tuning variables are listed at the end of `.env.example`.
2. `docker compose up -d`, open `https://relay.example.net`, sign in as the admin and set your own password.

MongoDB is only on an internal compose network with authentication on. The relay container runs as non-root
with a read-only root filesystem and no capabilities.

### Requirements on the proxy path

Whatever sits in front of the relay (Traefik in the example) must:

- **Pass WebSocket upgrades** on `/node/connect`. Traefik does this out of the box.
- **Not buffer responses.** Tokens must reach clients as they are generated. Traefik streams by default;
  do not add a buffering middleware.
- **Allow long requests.** A long generation can run for many minutes. Traefik v3 has no write timeout by
  default; if you set `respondingTimeouts` on the entrypoint, keep `writeTimeout` at `0` or well above your
  longest generation. The relay's own limits are `STREAM_IDLE_TIMEOUT_SECONDS` (default 10 min without a
  byte) and `STREAM_TOTAL_TIMEOUT_SECONDS` (default 2 h).
- **Not log bodies.** Traefik's access log never contains bodies; do not add plugins or middlewares that
  capture them. Invite and reset tokens travel in the URL fragment, so they never show up in access logs.
- **Allow large request bodies.** Multimodal requests carry images; the relay accepts up to
  `MAX_REQUEST_BODY_MB` (default 32).

### Locked out?

If the last admin forgot their password, reset it from a shell on the VPS. This needs shell access, which
is the intended bar:

```sh
docker compose exec relay dotnet OllamaRelay.Relay.dll reset-admin-password chris
```

It prints a generated password (or reads one from stdin), re-enables the account, ends its sessions and
forces a password change at the next login. The action is written to the audit log.

## Running a node (homelab, Docker or Podman)

1. In the relay UI go to **Nodes → Add a node**. The relay shows the node token **once**.
2. On the machine with Ollama (for llmster see [llmster nodes](#llmster-nodes)), put `deploy/node/compose.yaml` and a `.env` next to each other:

   ```sh
   RELAY_URL=wss://relay.example.net/node/connect
   NODE_TOKEN=orn_…
   OLLAMA_URL=http://127.0.0.1:11434
   ```

3. Start it with `docker compose up -d`, or with Podman:

   ```sh
   podman run -d --name ollama-relay-node --restart=always \
     --network=host --env-file .env ghcr.io/symphonic-navigator/ollama-relay-node:latest
   ```

**Rootless Podman as a systemd user service (Quadlet):** `deploy/node/ollama-relay-node.container` starts the
agent at boot and keeps it on the latest release.

```sh
mkdir -p ~/.config/ollama-relay-node ~/.config/containers/systemd
cp deploy/node/.env.example ~/.config/ollama-relay-node/node.env   # fill in RELAY_URL and NODE_TOKEN
chmod 600 ~/.config/ollama-relay-node/node.env
cp deploy/node/ollama-relay-node.container ~/.config/containers/systemd/
systemctl --user daemon-reload
systemctl --user start ollama-relay-node
sudo loginctl enable-linger "$USER"                     # run without a login session
systemctl --user enable --now podman-auto-update.timer  # pull the newest release (:latest) nightly
journalctl --user -u ollama-relay-node -f
```

The node shows up as online within a few seconds and reports its models. Go to **Publish** to give them
aliases and to **Grants** to hand them out.

**Why host networking:** Ollama listens on `127.0.0.1:11434` by default, which a container on a bridge
network cannot reach. Host networking reaches it without changing Ollama. The agent opens no port of its own.

**Without host networking** you can point `OLLAMA_URL` at the host, for example
`http://host.docker.internal:11434` (Docker, add `extra_hosts: ["host.docker.internal:host-gateway"]`) or
`http://host.containers.internal:11434` (Podman). That requires Ollama to listen beyond loopback
(`OLLAMA_HOST=0.0.0.0`), which exposes Ollama's full API, including model management, to your LAN.
That is why host networking is the recommended setup.

`RELAY_URL` must be `wss://`. Plain `ws://` is only accepted with `RELAY_ALLOW_INSECURE=true`, for local
development.

### llmster nodes

[llmster](https://lmstudio.ai/blog/0.4.0) is LM Studio's daemon without a GUI (LM Studio 0.4 or newer; start it
with `lms daemon up` and `lms server start`). To serve it instead of Ollama, set in the node's `.env`:

```sh
BACKEND=llmster
LLMSTER_URL=http://127.0.0.1:1234      # the default
LLMSTER_API_TOKEN=…                    # only if "Require Authentication" is on in LM Studio
```

The node reports the models from LM Studio's `GET /api/v1/models` (LLMs and embedding models, under their LM
Studio key such as `google/gemma-4-26b-a4b`), so publishing and granting work as for Ollama. In the node list
the admin UI shows the backend.

**How the Ollama API is emulated.** Ollama's native API is not OpenAI's plus some metadata: it streams NDJSON
instead of server-sent events, puts sampling parameters in `options`, sends images as bare base64, tool call
arguments as objects and timings in nanoseconds. llmster only speaks OpenAI's (and Anthropic's) API. So the
node translates:

| Client calls | Node calls llmster | Notes |
|---|---|---|
| `POST /api/chat` | `POST /v1/chat/completions` | Images become data URLs, tool calls and tool results get ids, streamed tool call fragments are joined, `reasoning_content` becomes `thinking` (dropped with `think: false`). |
| `POST /api/generate` | `POST /v1/chat/completions` | `system` and `prompt` become two messages. With `raw: true`: `POST /v1/completions`. |
| `POST /api/embed`, `/api/embeddings` | `POST /v1/embeddings` | |
| `POST /api/show` | `GET /api/v1/models` | Family, quantization, parameter size, context length and capabilities (`completion`, `tools`, `vision`, `thinking`, `embedding`). |
| `/v1/*` | the same path | Passed through as with Ollama. |

`options.temperature`, `top_p`, `top_k`, `min_p`, `seed`, `stop`, `presence_penalty`, `frequency_penalty` and
`repeat_penalty` are passed on, `options.num_predict` becomes `max_tokens`, and `format` (`"json"` or a JSON
schema) becomes a `json_schema` response format.

Limits of the emulation:

- **Context length and other load options** (`options.num_ctx`, `num_gpu`, …) have no effect. LM Studio fixes
  them when it loads a model: set them in LM Studio or with `lms load --context-length`.
- `keep_alive`, `template`, `context` and `suffix` are ignored. LM Studio's own idle TTL applies (JIT loaded
  models: 60 minutes by default).
- A call with an empty prompt or no messages (Ollama's "load this model") is answered at once with
  `done_reason: "load"`; llmster loads the model on the first real call.
- `total_duration`, `prompt_eval_duration` and `eval_duration` are measured on the node, `load_duration` is 0.
  Token counts come from llmster's usage report.
- `/api/version` and `/api/ps` are built by the relay as for any node; llmster's own version is not reported.

The node's allowlist is the same as for Ollama: an llmster node never loads, unloads or downloads models on the
relay's behalf.

## Connecting clients

Every user creates API keys under **API keys** (shown once, format `orl_…`).

| Dialect | Base URL | Endpoints |
|---|---|---|
| Ollama | `https://relay.example.net` | `POST /api/chat`, `/api/generate`, `/api/embed`, `/api/embeddings`, `/api/show`; `GET /api/tags`, `/api/ps`, `/api/version` |
| OpenAI | `https://relay.example.net/v1` | `POST /v1/chat/completions`, `/v1/completions`, `/v1/embeddings`, `/v1/responses`; `GET /v1/models`, `/v1/models/{model}` |

```sh
curl https://relay.example.net/api/chat \
  -H "Authorization: Bearer $OLLAMA_RELAY_KEY" \
  -d '{"model":"lit-writer","messages":[{"role":"user","content":"Hello!"}]}'
```

**Open WebUI:** add an Ollama connection with the base URL and the key as bearer token, or an OpenAI
connection with the `/v1` URL and the key.

Behaviour worth knowing:

- Model lists (`/api/tags`, `/v1/models`, `/api/ps`) are built by the relay and only contain the aliases
  granted to the caller. `alias` and `alias:latest` are the same model.
- An unknown model and a model you were not granted give the same 404.
- `keep_alive` is removed from requests (so nobody pins a model in memory forever); the node's Ollama
  default applies. Set `STRIP_KEEP_ALIVE=false` to pass it through.
- For OpenAI streaming the relay asks for a final usage chunk (`stream_options.include_usage`), so tokens
  can be counted. Clients receive that chunk too.
- When all nodes for a model are busy, requests wait up to `QUEUE_TIMEOUT_SECONDS` (default 30) and then get
  `503` with `Retry-After`. Each user can run `USER_MAX_CONCURRENT_STREAMS` (default 4) requests at once.
- When a client disconnects, the relay cancels the call on the node, which aborts the call to Ollama or llmster.
- Revoking a key or disabling a user stops their running requests immediately.

## Privacy and security notes

- **The relay sees content in transit.** Prompts and completions pass through the relay's memory in clear
  text, as with any HTTPS reverse proxy. Standard clients cannot do end-to-end encryption to the node.
  The relay never writes content to disk, logs, the database or error reports.
- **Leave `OLLAMA_DEBUG` off on nodes.** With it on, Ollama logs prompts itself. The same goes for verbose
  request logging in LM Studio on llmster nodes.
- Stored data: accounts, API key and token *hashes*, publications, grants, usage metadata (user, key,
  node, model, endpoint, timings, token counts, outcome) and an audit log. Raw usage records expire after
  30 days; daily totals are kept. IP addresses are not stored; failed logins go to stdout with the source IP.
- Passwords use argon2id (64 MiB, 3 iterations). API keys, node tokens, invite, reset and refresh tokens
  carry 256 random bits and are stored as SHA-256 hashes.
- Web sessions: 15 minute access tokens held in memory by the web app, plus a rotating refresh token in an
  `HttpOnly`, `Secure`, `SameSite=Strict` cookie scoped to `/mgmt/auth`. Reusing a rotated refresh token ends
  the whole session. Password change, disable and reset end all sessions.
- API keys work only on `/api` and `/v1`, never on the management API.
- Logins, invite redemption and failed API key attempts are rate limited per IP.
- Invite passwords are optional and stored as argon2id hashes. Wrong guesses count towards the per-IP limit
  and lock the link for 15 minutes after 5 misses. Send the password over a different channel than the link.
  The invitee sees neither the label nor the granted aliases before signing up.
- Aliases granted by an invite are resolved when the invite is redeemed: the user gets every node that
  publishes the alias at that moment. Aliases unpublished in the meantime are skipped.
- Forgotten passwords: the admin creates a reset link in **Users** (single use, 72 h). API keys stay valid.
- Deleting a user removes the account, keys, grants and sessions. Usage history stays and is shown as
  "deleted user (name)".

## Development

Requirements: .NET 10 SDK, Node.js 22 with pnpm, Docker (for the integration tests).

```sh
# Backend and node
dotnet build OllamaRelay.slnx
dotnet test tests/OllamaRelay.UnitTests
dotnet test tests/OllamaRelay.IntegrationTests   # starts MongoDB via Testcontainers

# Relay against a local MongoDB
docker run -d --name orl-mongo -p 27017:27017 mongo:8
JWT_SIGNING_KEY=$(openssl rand -base64 48) ADMIN_USERNAME=admin ADMIN_INITIAL_PASSWORD=change-me-please \
  COOKIE_SECURE=false dotnet run --project relay/backend/OllamaRelay.Relay   # http://localhost:8080

# Web UI with hot reload, proxying /mgmt to the relay
cd relay/frontend && pnpm install && pnpm dev   # http://localhost:5173

# A node against the local relay and a local Ollama
RELAY_URL=ws://localhost:8080 RELAY_ALLOW_INSECURE=true NODE_TOKEN=orn_… \
  dotnet run --project node/OllamaRelay.Node
```

The integration tests run the real relay, the real node agent and a fake Ollama (and a fake llmster) over real sockets with a
real MongoDB. They cover streaming in both dialects, alias rewriting both ways, both allowlists, cancel
propagation, queue timeout, node reconnect, immediate revocation and the no-content canary.

CI (`.github/workflows/ci.yml`) builds and tests every push and pull request, and publishes multi-arch
images (`linux/amd64`, `linux/arm64`) to `ghcr.io/symphonic-navigator/ollama-relay` and
`ghcr.io/symphonic-navigator/ollama-relay-node`:

| Trigger | Image tags |
| --- | --- |
| Push to `master` | `:edge`, `:sha-<short>` |
| Release tag `v1.2.3` | `:1.2.3`, `:1.2`, `:1`, `:latest`, `:sha-<short>` |
| Pre-release tag `v1.2.3-rc.1` | `:1.2.3-rc.1`, `:sha-<short>` |

`:latest` is always the newest release, never an unreleased build. Image tags carry no `v` prefix.
To release, bump `<Version>` in `Directory.Build.props`, merge, then tag the merge commit:

```sh
git tag v0.1.0 && git push origin v0.1.0
```

The relay ⇄ node wire protocol is specified in [docs/PROTOCOL.md](docs/PROTOCOL.md).

## License

[GNU Affero General Public License v3.0 or later](LICENSE). A Tidesson Communications project.
