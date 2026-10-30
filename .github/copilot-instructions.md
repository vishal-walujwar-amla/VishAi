# Instructions for GitHub Copilot in this repository

Before suggesting or making changes:
1. Read `PROJECT_CONTEXT.md`, `IMPLEMENTATION_STATUS.md` and `NEXT_STEPS.md` at the repository root, then `CLAUDE.md` for the detailed rules of each area.
2. Check `git status` and the recent commits (if the folder is a Git repository); otherwise compare file timestamps.
3. Continue the first unfinished task in `NEXT_STEPS.md`. Do not rebuild features listed as completed in `IMPLEMENTATION_STATUS.md`. Read the existing code before changing it and do not overwrite unrelated changes.
4. Keep the safety invariants listed in `CLAUDE.md` (read-only reports and console by default, audited actions, no secrets in files, approval before any migration writes, no constraint disabling).
5. Never write API keys, passwords, tokens or connection strings into code, configuration files or the handoff documents. Secrets belong in user-secrets or environment variables.

At the end of a session or milestone: update the three handoff files (completed / partial / pending work, test results, known issues, next tasks with file paths, commands and acceptance criteria) and run `scripts/Update-Handoff.ps1`, which refreshes the verification block and fails if a handoff file contains something that looks like a secret.
