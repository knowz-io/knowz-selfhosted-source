# Knowz Self-Hosted — Upgrade Notes

Release-specific operational guidance for self-hosted customers upgrading between versions. Read the section for the version you are moving **to** before pulling the image.

---

## Upgrading to 0.20.1

Take an encrypted backup, then upgrade. One small database migration applies on startup (an index on user permissions). It changes no data. Version 0.20.0 was never published.

```bash
knowz backup --edition selfhosted --encrypt --out knowz-before-0.20.1.tar.gz.enc
knowz runtime upgrade --edition selfhosted --version 0.20.1
```

**Shares through Knowz Cloud**

- "Voice and video replies" is a new choice when you share an item. It is off by default.
- Syncing a share now stores a visitor's file as an attachment on the item, with the visitor's name, caption and approval state. The relay deletes its copy only after your installation has confirmed that it stored the file.
- Revoking a share takes the page offline at once and first collects what visitors left. If a file cannot be stored, you are told and decide yourself.

**Stricter access checks**

- Every request checks that the user, the tenant and the membership are still active, and that the role is still valid. After an administrator changes someone's role, that person may have to sign in again.
- Tenant administrators can no longer change other administrators, their own vault permissions, or users who also belong to another tenant. A super administrator can.
- Administrators who are limited to certain vaults cannot manage users, vault permissions or tenant-wide prompts.
- An MCP connection that is pinned to one vault (`?vaultId=...`) stays within that vault and cannot reach administration.
- Items in a vault that holds encrypted content are left out of automatic processing.

---

## Upgrading to 0.18.0

Take an encrypted backup, then upgrade. Database migrations apply on startup.

```bash
knowz backup --edition selfhosted --encrypt --out knowz-before-0.18.0.tar.gz.enc
knowz runtime upgrade --edition selfhosted --version 0.18.0
```

New capabilities are off until you use them:

- **Peer Destinations** reach only Knowz Cloud plus the hosts you list in `Sync:AllowedPlatformHosts`, over HTTPS. Private or loopback peers additionally need `Sync:AllowPrivatePeerAddresses=true` (still allowlist-only; cloud metadata addresses stay blocked).
- **Encrypted records** are created only from the encrypted workspace. Ordinary knowledge is unchanged.
- The MCP `enrichment=false` option is not available in this edition and is rejected before anything is saved.

---

## Hosted MCP AllowedHosts vs selfhosted harden — GitHub #905 / #875

`#875` incorrectly tightened **MCP `appsettings.json`** `AllowedHosts` to `localhost;127.0.0.1;[::1]`. `#867` intended compose-only harden; that file is copied into GHCR `knowz-mcp` (`src/Knowz.MCP/Dockerfile`). On v0.44.2, Container Apps stayed Healthy (probes use `Host: localhost`) while `https://mcp.knowz.io/healthz` returned AGW 502 (public `Host: mcp.knowz.io` rejected by HostFiltering).

**Split (do not collapse these):**

| Surface | Default |
|---------|---------|
| MCP `appsettings.json` (shared / hosted image) | `*` — required for FD/AGW and Azure/custom hostnames |
| Selfhosted compose `ALLOWED_HOSTS` | localhost + loopback + `mcp`. Set `ALLOWED_HOSTS` for a public hostname. |
| Hosted Dockerfile ENV + `mcp.bicep` / App Service | `AllowedHosts=*` (env-overridable belt-and-suspenders) |

Do not bake localhost-only back into MCP `appsettings.json`.

---

## Kit hardening (DB host port, Swagger, AllowedHosts) — GitHub #867

Applies when you move **from 0.16.0** to any later release (0.16.1 through the current 0.18.x). Releases from 0.16.1 on ship these defaults in both the source compose file and the `knowz up` kit:

| Default | 0.16.0 | 0.16.1 and later |
|---------|--------|------------------|
| Database host port | Loopback `127.0.0.1:${DB_PORT:-5432}:5432` | Not published. Postgres stays on the compose network (`db:5432`) |
| Swagger / OpenAPI | Off in shipped `appsettings.json` | Still off, and config-gated only: `IsDevelopment()` no longer forces it on. Local debug: `ENABLE_SWAGGER=true` or `appsettings.Development.json` |
| API `AllowedHosts` | `*` | `localhost;127.0.0.1;[::1]`. Compose adds the container DNS name (`api` / `mcp`) |

### What you need to do

- Host-side `psql`: uncomment the loopback `ports:` block under `db` in the source `docker-compose.yml`. Never publish it on `0.0.0.0`.
- Local Swagger: `ENABLE_SWAGGER=true` in `.env`, then `docker compose up -d api`.
- Custom or public hostname: set `ALLOWED_HOSTS` to that FQDN plus `localhost;api;mcp` as needed. Bare `*` is no longer the default.

---

## Package Version Policy (2026-05-16+)

| Package family | Strategy |
|---|---|
| `System.IdentityModel.Tokens.Jwt` / `Microsoft.IdentityModel.*` | Align JWT to the latest 8.x patch (currently **8.16.0**) across all self-hosted projects. `Microsoft.IdentityModel.Protocols.OpenIdConnect` tracks the matched family release (currently **8.4.0**) — bump only when Microsoft ships matched versions. |
| `Azure.Storage.Blobs` | Pin to a single version across API + Infrastructure. Bump as a single commit (currently **12.27.0**). |
| `ModelContextProtocol.AspNetCore` | Preview track. Pinned to an exact preview build (currently **0.4.1-preview.1**, no floating range). Roll to GA when available. |

Last alignment: 2026-05-16 (`SelfHostedHealthHygiene`).

---

## Upgrading to the release containing `FIX_SelfhostedVectorDimsConfigurable`

**What changed:** The self-hosted API previously hardcoded the vector-search index dimension to `1536`. It now reads the dimension from configuration (`Embedding:Dimensions`), matching Knowz Cloud's `ARCH_EmbeddingConfigOwnership` design. The change is mandatory for parity and for supporting higher-dim embedding models (e.g. `text-embedding-3-large` → 3072).

### What you need to do

1. **Add the `Embedding` config block** before pulling the new image. Two new keys are required whenever Azure AI Search is in use:

   | Config key | Example | Notes |
   |---|---|---|
   | `Embedding:ModelName` (`Embedding__ModelName` env) | `text-embedding-3-small` | Must match the Azure OpenAI embedding deployment's model |
   | `Embedding:Dimensions` (`Embedding__Dimensions` env) | `1536` | **Must match the model's output dim:** `text-embedding-3-small` / `text-embedding-ada-002` → `1536`, `text-embedding-3-large` → `3072` |

   See `selfhosted/docs/CONFIGURATION.md` for the full table.

2. **Supply it via the mechanism you deployed with:**

   - **ARM / Azure Portal deployment (Standard or Enterprise):** re-run the deployment with the new `embeddingDimensions` (and `embeddingModelNameParam` on Enterprise) parameter. The templates default to `1536`; set explicitly if you're on `-3-large`.
   - **Bicep:** re-deploy `selfhosted-test.bicep` or `selfhosted-enterprise.bicep` with the new `embeddingDimensions` param. Container Apps pick up `Embedding__ModelName` / `Embedding__Dimensions` env vars.
   - **Terraform (Standard or Enterprise):** set `embedding_dimensions` in `terraform.tfvars`, `terraform apply`.
   - **Docker Compose:** set `EMBEDDING_MODEL_NAME` / `EMBEDDING_DIMENSIONS` in `.env` (both default to `text-embedding-3-small` / `1536` if unset).
   - **Manual / user-secrets:** `dotnet user-secrets set "Embedding:ModelName" "..."` and `dotnet user-secrets set "Embedding:Dimensions" "..."`.
   - **Key Vault:** add two secrets `Embedding--ModelName` and `Embedding--Dimensions`. `selfhosted/scripts/setup-sh-dev.ps1` pulls both into user-secrets automatically.

3. **Restart the API container.** If `Embedding:Dimensions` is not configured, the API fails to start with a clear error message and a pointer to `ARCH_EmbeddingConfigOwnership`. Fix the config and restart.

### Dim mismatch with an existing index

If your configured `Embedding:Dimensions` does not match the dim of the `contentVector` field in the already-deployed Azure AI Search index, vector search will return no results and/or fail at ingest time with a dim mismatch. The index field dim is fixed at index creation time — you cannot edit it in place. Options:

| Situation | Action |
|---|---|
| You are still on the same embedding model, just setting the config explicitly | Set `Embedding:Dimensions = 1536` (the prior hardcoded value) — nothing else changes. |
| You are switching embedding models (e.g. `-3-small` → `-3-large`) | Delete the search index, deploy the new config, then re-ingest. See below. |

**Selfhosted does not yet have a SuperAdmin "wipe + reprocess" endpoint** (that ships with Knowz Cloud via `FEAT_WipeAndReprocessEmbeddings`; the self-hosted parity NodeID `FEAT_SelfhostedWipeAndReprocess` is parked — no install base yet). For now, the manual procedure is:

```bash
# 1. Delete the search index (REST)
curl -X DELETE "https://<your-search>.search.windows.net/indexes/knowledge?api-version=2024-07-01" \
    -H "api-key: <admin-key>"

# 2. Update Embedding:Dimensions + AzureOpenAI:EmbeddingDeploymentName in config

# 3. Restart the API container. The index is auto-created on first use
#    (selfhosted/src/Knowz.SelfHosted.Infrastructure/Services/AzureSearchService.cs
#    — EnsureIndexExistsAsync) with the new dim.

# 4. Re-upload / re-sync your knowledge so new embeddings are generated.
```

### Verification

After restart, confirm the new dim is in use:

```bash
curl -s "https://<your-search>.search.windows.net/indexes/knowledge?api-version=2024-07-01" \
    -H "api-key: <admin-key>" \
    | jq '.fields[] | select(.name=="contentVector") | {name, dimensions: .dimensions}'
```

Expected output: `{"name":"contentVector","dimensions":1536}` (or `3072` if you switched).

The post-deploy smoke script (`selfhosted/scripts/post-deploy-smoke.sh`) exercises this end-to-end via its semantic-search step — a dim mismatch manifests as "seed content not found", failing the smoke loudly.

## Network access when moving to the loopback Compose kit

The updated PostgreSQL Compose files bind web, API and MCP to 127.0.0.1 by default. Check the Compose file installed by your CLI before upgrading. Older kits may publish on every interface. PostgreSQL stays inside the Compose network.

For local use, open the web address printed by setup. For a reverse proxy on the same machine, keep the loopback default. If another machine must reach a service directly, set `KNOWZ_BIND_ADDRESS` in the instance environment to the host's specific LAN IPv4 address before recreating the containers. This publishes all three services on that interface. Restrict inbound access and use TLS. Include the intended hostname plus `localhost;127.0.0.1;[::1];api;mcp` in `ALLOWED_HOSTS`. Check access from the intended client and verify published ports with `docker compose ps`.

For CLI-managed installations, run `knowz up --edition selfhosted --name <name>` after setting, changing or removing the override. Omit `--name <name>` for the default installation. The CLI rewrites the published addresses and keeps loopback available alongside a specific LAN address. Simply restarting the generated Compose file preserves the previous binding. For manual Compose installations, recreate the services with the updated environment. To return to local-only access, remove the override, repeat the appropriate step and confirm only loopback is published. Keep the existing volumes.
