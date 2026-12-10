<!--
Keep pull request bodies to Summary, Changes, Verification, and Risk.
Use a Conventional Commits title, for example: ci: add plugin checks
Do not include task identifiers, board references, worktree paths, or secrets.
-->

## Summary

<!-- What problem does this change solve, and why now? -->

## Changes

<!-- Bullet the concrete changes. Mention behavior and user-visible effects. -->

## Verification

<!-- Exact commands and results. Include CI workflow names when relevant. -->

- [ ] `dotnet format OcFleet.slnx --verify-no-changes`
- [ ] `dotnet build OcFleet.slnx -c Release --no-restore`
- [ ] `dotnet test OcFleet.slnx -c Release --no-build`
- [ ] `cd plugin && npm run lint && npm run format:check && npm run typecheck && npm test`
- [ ] `cd plugin && npm run build:gui` leaves tracked files unchanged

## Risk

<!-- Failure modes, rollout or rollback notes, and anything reviewers should scrutinize. -->
