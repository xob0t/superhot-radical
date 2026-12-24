# SUPERHOT on Radical

Read the engine's `AGENTS.md` and `docs/plan.md`, then this port's [README.md](README.md) and [docs/testing.md](docs/testing.md). This is the code-only port for the user's installed PC game.

- Keep the installation, real saves, and the earlier `superhot-vita` project read-only. Never launch the shipped player. Use `python -I port.py run --frames N` (hidden, muted, bounded) with the port's offline dn2cpp package. Write generated data and logs only under ignored `work/`.
- Game pack pins, managed compatibility passes, replacement shaders, controls, and route scripts belong here. Generic engine behaviour belongs in `xob0t/radical`. Cross-reference related PRs.
- Do not commit game data, binaries, decompiled source, shaders from the game, or SDK files. Write original changes and preserve upstream notices when reusing licensed code.
- Work in a separate worktree on an `<area>/<topic>` branch, run the relevant tests in [docs/testing.md](docs/testing.md), and open a PR against `main` with verification and remaining gaps. Follow Radical's gate policy for engine work.
- Follow Radical's local config, shared hardware, and lock rules. Read the Radical main checkout's `AGENTS.local.md` before touching Vita hardware, the build host, or their locks.
