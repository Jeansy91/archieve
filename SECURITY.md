# Security Policy

Archieve runs on your own server, holds the accounts of your family and friends and gives them access to your games folders. Security reports are taken seriously.

## Reporting a vulnerability

Please **do not** report security vulnerabilities through public GitHub issues or pull requests.

Instead, use GitHub's [private vulnerability reporting](https://github.com/Jeansy91/archieve/security/advisories/new) for this repository. Please include:

- a description of the issue and its impact,
- steps to reproduce or a proof of concept,
- the affected version (image tag, client version or commit).

You can expect an initial response within a few days. Once the issue is confirmed, a fix will be prepared and released, and you will be credited in the advisory unless you prefer otherwise.

## Supported versions

Only the latest release and the current `main` branch receive security fixes.

## Recommendations for operators

- The first account needs a token from the server's log. Do not pass that log on before you have created the account.
- Do not expose Archieve to the internet without HTTPS. Use a [reverse proxy](docs/admin/reverse-proxy.md) or, better, a VPN.
- Turn on the [two-factor sign-in](docs/user/account.md#two-factor-sign-in), at least for admins.
- Enter your proxy in `ARCHIEVE_TRUSTED_PROXIES`, and only that.
- Keep the backups of the database private. They contain the hashes of the passwords and the keys of the two-factor sign-in.
- Every account can download every game, so invite only people you trust.
