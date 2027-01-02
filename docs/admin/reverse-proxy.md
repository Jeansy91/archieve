# Reverse proxy and HTTPS

At home, `http://<your-server>:8080` is enough. For access from outside, use a VPN or a reverse proxy with HTTPS. Archieve has no HTTPS of its own. [Passkeys](../user/account.md#passkeys) need HTTPS and an address with a name, at home too.

## Tell Archieve about the proxy

Without this, all users seem to come from the same address and share the limit for sign-in attempts. Enter the address or network of your proxy in `compose.override.yaml`:

```yaml
services:
  archieve:
    environment:
      ARCHIEVE_TRUSTED_PROXIES: 172.16.0.0/12
```

Several are separated by commas. Use only addresses that really belong to your proxy, because Archieve believes them who a visitor is. `172.16.0.0/12` covers the usual Docker networks.

If nobody should get past the proxy, do not publish the port to your whole network:

```yaml
    ports: !override
      - "127.0.0.1:8080:8080"
```

## Caddy

```
archieve.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

## nginx

```nginx
server {
    listen 443 ssl;
    server_name archieve.example.com;
    # ssl_certificate and ssl_certificate_key as usual

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        # Games are large: pass them on instead of collecting them first.
        proxy_buffering off;
        proxy_read_timeout 1h;
    }
}
```

## Traefik

```yaml
services:
  archieve:
    networks: [traefik]
    labels:
      - traefik.enable=true
      - traefik.http.routers.archieve.rule=Host(`archieve.example.com`)
      - traefik.http.routers.archieve.tls=true
      - traefik.http.services.archieve.loadbalancer.server.port=8080

networks:
  traefik:
    external: true
```

Adapt the name of the network, and add your certificate resolver if you use one.

## Downloads through a proxy

Interrupted downloads continue only if the proxy passes on requests for parts of a file (`Range`). The examples above do. Some services in front of a server, such as tunnels, limit the size or duration of a transfer. The client then falls back to loading an archive as a whole, which needs more space for a while.
