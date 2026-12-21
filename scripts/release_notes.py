#!/usr/bin/env python3
"""Compute the next 0.x release from first-parent Conventional Commits."""

import base64
import os
import re
import subprocess
import sys

BASELINE = "ed957ea78c58a720103d232f1de8a09d8cb730a3"
CONVENTIONAL = re.compile(r"^([a-z]+)(?:\([^\n)]+\))?(!)?:\s+(\S.*)$", re.I)
STABLE_TAG = re.compile(r"^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$")


def git(*args):
    return subprocess.check_output(["git", *args], text=True).strip()


def plan(messages, version):
    groups = {"Breaking changes": [], "Features": [], "Fixes": []}
    for message in messages:
        lines = message.strip().splitlines()
        if not lines:
            continue
        # A GitHub merge commit has the PR title after its merge header.
        title = next((line.strip() for line in lines[1:] if line.strip()), "") if lines[0].startswith("Merge pull request ") else lines[0]
        pr = re.match(r"Merge pull request #(\d+)", lines[0])
        if pr:
            title += f" (#{pr[1]})"
        match = CONVENTIONAL.match(title)
        breaking = bool(re.search(r"(?m)^BREAKING[ -]CHANGE:\s*\S", message)) or bool(match and match[2])
        if breaking:
            groups["Breaking changes"].append(title)
        elif match and match[1].lower() in ("feat", "fix"):
            groups["Features" if match[1].lower() == "feat" else "Fixes"].append(title)
    if not any(groups.values()):
        return None, ""
    major, minor, patch = version
    if groups["Breaking changes"]:
        version = (major, minor + 1, 0) if major == 0 else (major + 1, 0, 0)
    elif major > 0 and groups["Features"]:
        version = (major, minor + 1, 0)
    else:
        version = (major, minor, patch + 1)
    notes = "\n\n".join("## " + name + "\n" + "\n".join("- " + item for item in items) for name, items in groups.items() if items)
    return version, notes + "\n"


def main():
    head = git("rev-parse", "HEAD")
    first_parents = set(git("rev-list", "--first-parent", head).splitlines())
    candidates = []
    for tag in git("tag", "--merged", head, "--list", "v*").splitlines():
        match = STABLE_TAG.fullmatch(tag)
        # A rerun after creating a draft must compute the same version.
        commit = git("rev-list", "-n", "1", tag)
        if match and commit != head and commit in first_parents:
            candidates.append((tuple(map(int, match.groups())), tag))
    if candidates:
        version, base = max(candidates)
    else:
        version, base = (0, 0, 1), BASELINE
        subprocess.run(["git", "merge-base", "--is-ancestor", base, head], check=True)
    messages = git("log", "--first-parent", "--format=%B%x00", f"{base}..{head}").split("\x00")
    next_version, notes = plan(messages, version)
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"release={'true' if next_version else 'false'}", file=output)
        if candidates:
            print(f"base_tag={base}", file=output)
        if next_version:
            print("version=" + ".".join(map(str, next_version)), file=output)
            print("notes_b64=" + base64.b64encode(notes.encode()).decode(), file=output)


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as error:
        print(f"Cannot calculate release: {error}", file=sys.stderr)
        sys.exit(1)
