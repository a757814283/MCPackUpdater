# MCPackUpdater

Self-hosted Minecraft modpack release manager and manifest server.

MCPackUpdater uploads a ZIP of your modpack, generates a stable `manifest.json`, archives the previous release by version, and serves the files for the **PackUp** client auto-updater. The admin UI is protected with HTTP Basic authentication.

- Admin UI: `http://<host>:8080/admin/`
- Latest manifest: `http://<host>:8080/overrides/latest/manifest.json`
- Archived manifest: `http://<host>:8080/overrides/<version>/manifest.json`

## Quick start

```bash
docker run -d --name mcpackupdater \
  -p 8080:8080 \
  -e MCPACK_ADMIN_USERNAME=admin \
  -e MCPACK_ADMIN_PASSWORD=change-me \
  -v /path/to/overrides:/data/overrides \
  -v /path/to/state:/data/state \
  a757814283/mcpackupdater:latest
```

Or with the repository's compose file:

```bash
docker compose -f docker-compose.hub.yml up -d
```

Set a strong `MCPACK_ADMIN_PASSWORD`; for public deployments put an HTTPS reverse proxy in front of the container.

## Links

- Source code, deployment guide, and Unraid template: <https://github.com/a757814283/MCPackUpdater>
- License: MIT
