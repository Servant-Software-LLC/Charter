# Running a Charter review relay

A relay lets one `charter review` be opened from another device, such as a phone. It is **optional**:
Charter works without one, and ships with no relay address. See "Reviewing from another device" in the
repository README for what it does and what passes through it.

You need a server with Docker, a reverse proxy that terminates TLS (the snippet here is for Caddy), a
hostname pointing at the server, and a GitHub account to sign in with.

## Set up

1. **Create a GitHub OAuth app** at github.com → Settings → Developer settings → OAuth Apps.
   - Homepage URL: `https://<your hostname>`
   - Authorization callback URL: `https://<your hostname>/signin/callback`
   - Generate a client secret. The relay requests no scopes.
2. **Copy** `docker-compose.yml` and `.env.example` to the server (as `.env`) and fill in `.env`.
   Keep `.env` readable only by you: it holds the client secret.
3. **Create the data directory**, writable by the image's user: `mkdir data && sudo chown 1654:1654 data`.
4. **Start it**: `docker compose up -d`. Check `docker compose logs` and `curl` the health route from the
   proxy's network: `http://charter-relay:8080/healthz` answers `ok`.
5. **Add the proxy route** from `Caddyfile.snippet` and reload the proxy.
6. Open `https://<your hostname>/` and sign in.

## Attach a machine

On each machine that authors plans:

```
charter relay login https://<your hostname>
```

It prints a link and a short code. Open the link in a browser where you are signed in to the relay and
approve the code. Then `charter review <plan.charter.md> --relay` prints the review's public URL.

## What is on the server

`data/relay-state.json` holds hashes of machine tokens and a table of review ids with their plan file
names. `data/keys/` holds the keys that sign the session cookie. Neither holds plan text. Back up `data/`
if you want sign-ins and attached machines to survive a rebuild of the server; losing it only means
signing in and running `charter relay login` again.

## Updating

`docker compose pull && docker compose up -d`. Reviews in progress reconnect by themselves.
