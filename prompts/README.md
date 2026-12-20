# Phase kickoff prompts

One prompt per milestone of `SPECS.md` §14 (phases 0–11).

## How to use

1. Open OpenCode in the Eva repository — the agent team loads automatically
   (`AGENTS.md` + `.opencode/agents/`).
2. Paste the prompt of the phase you are starting into a **fresh session**.
3. The lead agent follows the round loop from `AGENTS.md`: evidence → plan → delegate →
   review/QA until PASS → report, then commits `Phase N: <title>`.
4. When the phase report shows all DoD criteria met, start the next phase in a new
   session with the next prompt.

## Platform map

| Phases | Platform |
|---|---|
| 0–6 | Linux (dev machine) |
| 7 | Switch to the Windows work machine |
| 8–11 | Windows |

Windows-only work (WGC capture, NAudio, MSAL/M365, Inno Setup) must not start on Linux —
see platform discipline in `AGENTS.md`.

## Note

These prompts are kickoffs, not contracts: `SPECS.md` §14 stays the binding Definition of
Done. If a prompt and the spec disagree, the spec wins.