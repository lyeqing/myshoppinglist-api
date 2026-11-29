"""Validate a manually selected successful main build before exposing deploy secrets."""
import html
import json
import os
import re
import subprocess
import sys

def api(path):
    return json.loads(subprocess.check_output(["gh", "api", path], text=True))

def select(repo, run_id, component):
    if not re.fullmatch(r"[1-9][0-9]{0,18}", run_id):
        raise ValueError("Enter a numeric successful build run ID")
    if component not in ("frontend", "backend"):
        raise ValueError("Invalid component")
    run = api(f"repos/{repo}/actions/runs/{run_id}")
    workflow = api(f"repos/{repo}/actions/workflows/build.yml")
    if not (run["repository"]["full_name"] == repo
            and run["head_repository"]["full_name"] == repo
            and run["head_branch"] == "main" and run["event"] == "push"
            and run["workflow_id"] == workflow["id"]
            and run["status"] == "completed" and run["conclusion"] == "success"
            and re.fullmatch(r"[a-f0-9]{40}", run["head_sha"])):
        raise ValueError("Only a successful completed main push build from this repository can deploy")
    sha = run["head_sha"]
    name = f"{component}-{sha}-{run['run_attempt']}"
    artifacts = api(f"repos/{repo}/actions/runs/{run_id}/artifacts?per_page=100")["artifacts"]
    candidates = [a for a in artifacts if a["name"] == name and not a["expired"]]
    if len(candidates) != 1:
        raise ValueError("The selected build artifact is missing, expired or ambiguous")
    artifact = candidates[0]
    if not re.fullmatch(r"sha256:[a-f0-9]{64}", artifact.get("digest", "")):
        raise ValueError("Artifact has no trustworthy archive digest")
    if not (artifact.get("workflow_run", {}).get("id") == int(run_id)
            and artifact["workflow_run"].get("head_sha") == sha):
        raise ValueError("Artifact identity does not match the build")
    return run, artifact

def main():
    if os.environ.get("GITHUB_REF") != "refs/heads/main":
        raise SystemExit("Dispatch deployment from main only")
    repo, run_id, component = os.environ["GITHUB_REPOSITORY"], os.environ["BUILD_RUN_ID"], sys.argv[1]
    run, artifact = select(repo, run_id, component)
    sha = run["head_sha"]
    previous = None
    for deployment in api(f"repos/{repo}/deployments?environment=production&per_page=30"):
        statuses = api(f"repos/{repo}/deployments/{deployment['id']}/statuses?per_page=1")
        if statuses and statuses[0]["state"] == "success":
            previous = deployment["sha"]
            break
    changes = "Initial deployment; review the full commit and build summary."
    comparison = f"https://github.com/{repo}/commit/{sha}"
    if previous and previous != sha:
        comparison = f"https://github.com/{repo}/compare/{previous}...{sha}"
        diff = api(f"repos/{repo}/compare/{previous}...{sha}?per_page=100")
        changes = "\n".join(f"{c['sha'][:12]} {c['commit']['message'].splitlines()[0]}" for c in diff["commits"])
        changes += f"\nTotal commits: {diff['total_commits']}. Use the comparison link for the complete file diff."
    elif previous == sha:
        changes = "Redeployment of the currently recorded successful commit."
    values = {"sha": sha, "artifact_id": str(artifact["id"]), "archive_digest": artifact["digest"][7:]}
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as f:
        for key, value in values.items():
            f.write(f"{key}={value}\n")
    summary = f"""## Approved {component} deployment

Selected commit: [{sha}](https://github.com/{repo}/commit/{sha})

Commit date: {run['head_commit']['timestamp']} · Build completed: {run['updated_at']}

Approved by: {os.environ['GITHUB_ACTOR']} using Run workflow. Build run: [{run_id}]({run['html_url']}); attempt {run['run_attempt']}; immutable artifact {artifact['id']}.

[Changes since the last successful production deployment]({comparison})

<pre>{html.escape(changes)}</pre>

This request deploys the selected artifact without rebuilding. Migrations/imports are not executed. The server's initial-cutover lock must be explicitly enabled separately.
"""
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as f:
        f.write(summary)

if __name__ == "__main__":
    main()
