# Contributing to Archieve

Thanks for your interest in Archieve! Bug reports, ideas and pull requests are welcome, in English or German.

## Before you start

- **Bugs and ideas:** open an issue with one of the templates. For larger changes, please open an issue first, so that we can agree on the approach.
- **Security issues:** do not open a public issue, follow [SECURITY.md](SECURITY.md).
- **Games:** do not attach game files, and do not use real covers in tests or screenshots. Made-up games are fine.
- **Code from other projects:** only if its licence allows it, with a notice.

## Development setup

You need the .NET 10 SDK, Node.js 22 and, for the client, Rust with the [prerequisites of Tauri](https://tauri.app/start/prerequisites/).

```bash
# Server, http://localhost:8080
cd server
ARCHIEVE_DATA=../data ARCHIEVE_GAMES=../games dotnet run --project Archieve.Server --urls http://localhost:8080

# Web app, passes /api on to the server
cd web
npm install
npm run dev

# Client, needs the web app running
cd client
npx @tauri-apps/cli@2 dev
```

[architecture.md](docs/architecture.md) explains how the parts fit together.

## Tests

```bash
cd server && dotnet test --solution Archieve.slnx
cd web && npm run build
cd client && cargo test && cargo clippy --all-targets && cargo fmt --check
```

`client` needs the built web app, so run `npm run build` in `web` first. New endpoints need a test in `server/Archieve.Server.Tests`, which starts a real server with an empty database.

**Database changes** need a migration:

```bash
cd server
dotnet tool restore
dotnet ef migrations add <Name> --project Archieve.Server -o Data/Migrations
```

## Website, guides and wiki

The website and the wiki are generated from the Markdown in `docs/`: `docs/admin` and `docs/user` in English, the same files under `docs/de` in German. A change goes into both languages. Do not edit the wiki by hand, it is overwritten.

```bash
cd website
npm ci
npm run dev
npm run build                                # also checks links, anchors and images
cd ..
node scripts/wiki-sync/build.mjs /tmp/wiki
```

## Guidelines

- Code, identifiers and comments are in English. Texts of the web app and error messages of the API are in German, in the informal form.
- Errors that users should see go through `Api/Problems.cs`.
- The contents of game files, NFO files of other programs and the users' own pictures are never changed. Game files are renamed, or converted with the original kept, only when an admin clicks for it (`Library/StorageRenamer.cs`, `Library/StorageConverter.cs`).
- Colours only through the variables in `web/src/style.css`, always for light and dark.
- Commit messages follow [Conventional Commits](https://www.conventionalcommits.org), such as `feat(client): …` or `fix(server): …`.
- One pull request, one topic. Say what you have tested and what not.

## Releasing

1. Move the entries under `## [Unreleased]` in `CHANGELOG.md` to a new section `## [X.Y.Z] - YYYY-MM-DD` and update the links at the bottom.
2. Set the same version in `client/Cargo.toml` and `client/Cargo.lock`.
3. Merge that and push a tag `vX.Y.Z` on the commit.

GitHub then publishes the image and creates the release with the Windows installer.

The installers from `main` and from tags are signed with [minisign](https://jedisct1.github.io/minisign/), with the secret `CLIENT_SIGNING_KEY` of the environment `client-signing`. Installed clients accept only updates that match `client/update.pub`. If you exchange the key, they have to be installed again by hand.

## License

By contributing, you agree that your contributions are licensed under the [GNU Affero General Public License v3.0](LICENSE).
