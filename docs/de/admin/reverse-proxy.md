# Reverse Proxy und HTTPS

Zu Hause reicht `http://<dein-server>:8080`. Für den Zugriff von außen nimm ein VPN oder einen Reverse Proxy mit HTTPS. Archieve selbst kann kein HTTPS. [Passkeys](../user/account.md#passkeys) brauchen HTTPS und eine Adresse mit Namen, auch zu Hause.

## Archieve den Proxy nennen

Ohne diese Angabe scheinen alle Nutzer von derselben Adresse zu kommen und teilen sich die Anmeldeversuche. Trage die Adresse oder das Netz deines Proxys in die `compose.override.yaml` ein:

```yaml
services:
  archieve:
    environment:
      ARCHIEVE_TRUSTED_PROXIES: 172.16.0.0/12
```

Mehrere trennst du mit Komma. Nimm nur Adressen, die wirklich zu deinem Proxy gehören, denn ihnen glaubt Archieve, wer ein Besucher ist. `172.16.0.0/12` deckt die üblichen Docker-Netze ab.

Soll niemand am Proxy vorbeikommen, gib den Port nicht im ganzen Netz frei:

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
    # ssl_certificate und ssl_certificate_key wie gewohnt

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        # Spiele sind groß: gleich weitergeben, nicht erst sammeln.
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

Passe den Namen des Netzes an und ergänze deinen Certificate Resolver, falls du einen nutzt.

## Downloads über einen Proxy

Unterbrochene Downloads gehen nur weiter, wenn der Proxy Anfragen nach Teilen einer Datei (`Range`) durchreicht. Die Beispiele oben tun das. Manche Dienste vor einem Server, etwa Tunnel, begrenzen Größe oder Dauer einer Übertragung. Dann lädt der Client ein Archiv erst ganz und braucht so lange mehr Platz.
