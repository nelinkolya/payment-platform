@AGENTS.md

## Claude Code specifics

- Communicate with the maintainer in Ukrainian; code, identifiers, commit messages and code comments in English. `docs/` is written in Ukrainian, except scenario notes in `docs/scenarios/` (English, interview practice).
- Subagents in `.claude/agents/`:
  - `code-reviewer` — two-provider review (Claude + Codex) before a PR is merged.
  - `test-runner` — runs tests and returns a short failure summary; use it instead of reading long test output.
  - `code-searcher` — cheap read-only search across the repository.
- Hooks in `.claude/settings.json`:
  - after every Edit/Write the file is formatted (CSharpier for `.cs`, Prettier for `src/Payment.Web`), so do not reformat by hand;
  - before the turn ends, uncommitted changes are verified (`dotnet build` + unit tests, web typecheck + lint + tests). If it reports failures, fix them rather than ending the turn.
- Docker runs on a remote host here (`DOCKER_HOST`). Local services reach it through the address in user secrets (`dotnet user-secrets list --project src/Payment.Api`), not `localhost`.
