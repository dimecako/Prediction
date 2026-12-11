"""Find the success marker for the triggering daily workflow, or skip a no-op run."""
import os
import re
from urllib.parse import urlencode

from daily_schedule import github_json


def find_artifact(repository, run_id, token, api_url, request_json=github_json):
    base = f"{api_url.rstrip('/')}/repos/{repository}/actions/runs/{run_id}"
    page = 1
    matches = []
    while True:
        query = urlencode({"per_page": 100, "page": page})
        artifacts = request_json(f"{base}/artifacts?{query}", token)["artifacts"]
        matches.extend(a["name"] for a in artifacts
                       if not a["expired"] and a["name"].startswith("daily-success-"))
        if len(artifacts) < 100:
            break
        page += 1
    if len(matches) > 1:
        raise ValueError("Multiple daily-success markers in the triggering run.")
    if matches:
        if not re.fullmatch(r"daily-success-\d{4}-\d{2}-\d{2}", matches[0]):
            raise ValueError("Invalid daily-success marker name.")
        return matches[0]

    page = 1
    while True:
        query = urlencode({"per_page": 100, "page": page, "filter": "latest"})
        jobs = request_json(f"{base}/jobs?{query}", token)["jobs"]
        for job in jobs:
            if job["name"] != "daily":
                continue
            steps = [step for step in job["steps"]
                     if step["name"] == "Record successful daily execution"]
            if len(steps) == 1 and steps[0]["conclusion"] == "skipped":
                return None
            raise ValueError("Successful daily run is missing its daily-success marker.")
        if len(jobs) < 100:
            raise ValueError("Could not verify the triggering daily job.")
        page += 1


if __name__ == "__main__":
    artifact = find_artifact(
        os.environ["GITHUB_REPOSITORY"], os.environ["RUN_ID"],
        os.environ["GH_TOKEN"], os.environ["GITHUB_API_URL"])
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"run={'true' if artifact else 'false'}", file=output)
        if artifact:
            print(f"name={artifact}", file=output)
    if not artifact:
        print("[COPILOT] Daily workflow skipped execution; no model tickets triggered.")
