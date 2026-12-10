# Security policy

## Supported versions

oc-fleet is pre-1.0. Security fixes land on the `dev` integration branch and in
the latest tagged release. Older tags may not receive fixes.

## Reporting a vulnerability

Use GitHub's private vulnerability reporting:

1. Open the repository Security tab.
2. Select **Report a vulnerability**.
3. Include the affected version or commit, a minimal reproduction, and the
   impact you believe is possible.

Do not open a public issue, discussion, or pull request for a security problem.
Do not include working exploit code against a deployed instance in a public
report.

If private reporting is unavailable, contact the repository owner through their
GitHub profile before disclosing details publicly.

## Scope

In scope:

- the C# engine and its SQLite board data;
- the OpenCode plugin, RPC transport, and GUI/TUI rendering;
- CI workflows and release artifacts in this repository.

Out of scope:

- vulnerabilities in OpenCode itself, third-party models, or upstream
  dependencies (report those upstream; Dependabot tracks updates here);
- findings that require a compromised local machine or an already-leaked token;
- missing hardening that does not cross a trust boundary.

## Handling secrets

Never commit credentials. Use GitHub Actions' `GITHUB_TOKEN` with the minimum
permissions declared in each workflow. Report any accidentally committed secret
through private vulnerability reporting so it can be revoked and removed.
