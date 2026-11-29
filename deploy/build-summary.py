"""Record the immutable build identity and explain how to approve that artifact."""
import datetime
import html
import json
import os
from pathlib import Path
import re
import subprocess
import sys

component = sys.argv[1]
assert component in ("frontend", "backend")
sha, repo = os.environ["GITHUB_SHA"], os.environ["GITHUB_REPOSITORY"]
assert re.fullmatch(r"[a-f0-9]{40}", sha)
run, attempt = os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_RUN_ATTEMPT"]
assert run.isdigit() and attempt.isdigit()
def git(*args):
    return subprocess.check_output(["git", *args], text=True).strip()
event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
before = event.get("before", "")
valid_before = re.fullmatch(r"[a-f0-9]{40}", before) and before != "0" * 40
range_ = f"{before}..{sha}" if valid_before else sha
commits = git("log", "-50", "--format=%h %s", range_)
changes = git("diff", "--stat", before, sha) if valid_before else git("show", "--stat", "--format=", sha)
metadata = {
    "component": component, "revision": sha, "repository": repo,
    "run_id": int(run), "run_attempt": int(attempt),
    "commit_date": git("show", "-s", "--format=%cI", sha),
    "built_at": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "previous_push": before if valid_before else None,
}
Path("artifacts/build.json").write_text(json.dumps(metadata, indent=2) + "\n")
summary = f"""## {component.title()} build ready for manual approval

Commit: [{sha}](https://github.com/{repo}/commit/{sha})

Commit date: {metadata['commit_date']} · Built: {metadata['built_at']}

Build run ID: **{run}** · Attempt: {attempt}

Production is unchanged. Open **Actions → Deploy tested build → Run workflow**, leave the branch as **main**, and enter build run ID **{run}** to approve this exact successful artifact. No rebuild or PR is required. A failed/cancelled run cannot be deployed.

### Changes in this push (up to 50 commits)
<pre>{html.escape(commits)}</pre>

<pre>{html.escape(changes)}</pre>

The deployment summary compares this commit with the last successful production release, including earlier unpublished pushes. Artifacts expire after 30 days; rebuild an expired artifact before approving it.
"""
with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as f:
    f.write(summary)
