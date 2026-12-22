# Contributing to Querithm

Querithm is open source under the [GNU GPL v3.0](LICENSE) (GPL-3.0-only). Contributions come in as pull requests;
GitHub Issues are turned off for now.

**Security problems:** do not open a pull request for them. Follow [SECURITY.md](SECURITY.md).

## Before you start

- Read the parts of [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) your change touches. It holds the design and every decision.
- Look in [docs/OPEN-ITEMS.md](docs/OPEN-ITEMS.md) and the [development backlog](docs/plans/README.md) for known open work.
- For a large change, open a draft pull request with the idea first, before you write all of the code.

## Set up

The prerequisites and commands are in the README under [Develop](README.md#develop).

## Rules for a change

The full rules are in [CLAUDE.md](CLAUDE.md); they apply to people and AI agents alike. The main ones:

- Keep the three processes apart: no SQL or driver code in Rust, no window or keyring code in .NET.
- A feature or fix covers every engine. Where an engine cannot support it, it says why.
- Never edit `src/ipc/contract.ts` by hand. Change the C# contract and run `pnpm gen:contract`.
- Never use regular expressions on SQL text. Use the engine's lexer or parser.
- Never commit real credentials, host names or connection strings.
- A new dependency needs a license that fits GPL-3.0, and a row in the ARCHITECTURE §2 table.

## Pull requests

1. Branch from `dev` and open the pull request against `dev`.
2. Keep it to one topic. Say what changed and why.
3. Add tests. A bug fix needs a test that fails without the fix.
4. Run `pnpm typecheck` and `pnpm test`, and say in the pull request which checks you ran.

## License of contributions

By contributing you agree that your work is licensed under GPL-3.0-only, the license of the project. Submit only work
that you have the right to license this way.
