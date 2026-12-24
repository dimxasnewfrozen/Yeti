---
name: yeti-pr
description: Open, check, review and merge a Yeti pull request on GitHub without the gh CLI. It pushes the branch, opens the PR through the GitHub REST API with the git credential helper's token, watches CI check runs and reads failing logs, runs the pr-reviewer agent, posts the review, and merges only after the human's OK and green CI. Use when a milestone or fix branch is ready for main, when asked "is there a PR", to check a PR's CI, or to review or merge one.
---

# Yeti pull requests

The repo is `dimxasnewfrozen/Yeti` (public). The `gh` CLI is **not installed**, so use `curl` against the REST API with the token that Git Credential Manager already holds. The rules:

- **Merge only with the human's explicit OK, and only on green CI.** An earlier OK doesn't carry over to a new PR or to new commits.
- **Never print the token.** Read it into a variable inside the same command that uses it.
- **Never force-push `main`.**
- The PR body and commits end with the attribution lines from the session's system reminder.
- Don't put the human's email address or other personal details into anything sent to GitHub.

## Token and API helper (Git Bash)
Define the helper at the start of every Bash command that calls the API, because shell state doesn't persist between calls:

```bash
gh_api() { # gh_api METHOD PATH [JSON_FILE]
  local tok; tok=$(printf 'protocol=https\nhost=github.com\n\n' | git credential fill | sed -n 's/^password=//p')
  curl -sS -X "$1" -H "Authorization: Bearer $tok" -H "Accept: application/vnd.github+json" \
    -H "X-GitHub-Api-Version: 2022-11-28" ${3:+--data-binary "@$3"} "https://api.github.com/repos/dimxasnewfrozen/Yeti$2"
}
```

Parse responses with `python -c "import json,sys; ..."`, which is available. Write JSON bodies to a file in the scratchpad, not inline, so quotes and newlines survive.

## 1. Before opening
- The branch is up to date with `origin/main`: `git fetch origin && git merge origin/main`. Resolve any conflicts, then build.
- The orchestrator's integration run of the AGENTS.md verification list has passed on the branch, and its results are in hand for the PR body.
- Docs are current: DECISIONS, MILESTONES (what was built), ROADMAP (what is next, known issues), DESIGN, and the DocFX guides when behaviour users see changed.
- Run the **pr-reviewer** agent on `origin/main...<branch>`, in the main checkout or a worktree that no one else is building in. Fix blockers and importants (through the author agent), then re-review the fixes only.

## 2. Open the PR
```bash
git push -u origin <branch>
```
Write `pr.json`:
```json
{ "title": "M<n>: <short title>", "head": "<branch>", "base": "main", "body": "<markdown>" }
```
The body has these sections:
- **Summary:** what it is and why, with decision IDs (D-xxx).
- **What changed:** grouped by area.
- **Contracts changed:** public API changes, or "none".
- **Verification:** the commands and results, test counts, goldens or benchmarks if relevant, and the smoke flows.
- **Review:** the reviewer's verdict and what was fixed.
- **Human checks:** anything only a person can verify.
- The attribution line.

Then:
```bash
gh_api POST /pulls pr.json | python -c "import json,sys; d=json.load(sys.stdin); print(d.get('number'), d.get('html_url') or d)"
```
Link the PR in the session (`link_pull_request`, when T3 tools are available) and give the human its URL.

- **A deliberate look change** (new lighting, a re-baselined golden set) fails the `sdl3-lavapipe` comparison with the previous green capture on main.
  - Declare it before the next push: add the `look-change` label (`POST /issues/<number>/labels` with `{"labels":["look-change"]}`).
  - Put `[look-change]` in the merge commit title, so main's run skips the comparison too and becomes the new reference.
  - Only do this after the human approved the new look.

## 3. Watch CI
CI is `.github/workflows/ci.yml`: build and test on Windows and Ubuntu, editor tests under xvfb, package-e2e, publish-windows, docker, docs and format. Get the head SHA, then the check runs:
```bash
gh_api GET "/commits/<sha>/check-runs?per_page=100" | python -c "import json,sys; [print(r['name'], r['status'], r['conclusion']) for r in json.load(sys.stdin)['check_runs']]"
```
- Don't sleep-poll. When the PR tools are available, use the session's PR watch. Otherwise check again when the human asks, or after other work.
- **For a failure,** list the jobs of the run (`GET /actions/runs/<run_id>/jobs`), then fetch the failing job's log. `GET /actions/jobs/<job_id>/logs` returns a redirect, so add `-L` to curl. Read the tail and the first `error` lines.
- Fix the cause on the branch (route it to the owning agent), push, and watch again. Rerun a job that looks flaky only once (`POST /actions/jobs/<job_id>/rerun`), and report the flake.

## 4. Post a review (when asked)
Send the pr-reviewer's report as one PR comment:
```bash
python -c "import json,sys; print(json.dumps({'body': open(sys.argv[1], encoding='utf-8').read()}))" review.md > c.json
gh_api POST /issues/<number>/comments c.json
```
Inline review comments are only for findings tied to a specific line, and only if the human asks for them. Use `POST /pulls/<number>/reviews` with `event: "COMMENT"`, never `APPROVE` or `REQUEST_CHANGES` on the human's behalf.

## 5. Merge (only after the human's OK and green CI)
Write `m.json`:
```json
{ "merge_method": "merge", "commit_title": "Merge <title> (#<number>)" }  // add " [look-change]" when the PR declared one
```
Then merge, and update local `main`:
```bash
gh_api PUT /pulls/<number>/merge m.json
git checkout main && git pull --ff-only
```
- **After merging:** delete the remote branch (`DELETE /git/refs/heads/<branch>`), remove worktrees and local branches, and record the merge (date and PR number) in `docs/MILESTONES.md` and the orchestrator's memory.
- **If GitHub refuses the merge** (conflict, or a required check failed), report why. Don't retry with force.
