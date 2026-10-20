## Merged feature branches are pruned, and GitHub deletes them on merge

### Project

**Added**
- `CLAUDE.md` "Prune the branches we create" (user rule, 2026-10-20) and `team_workflow.md` step 10: after a merge and the `master` catch-up, `git fetch --prune origin` and `git branch -d` the feature branch; the remote holds only `master` and the branch in flight (WB-0034).

**Changed**
- The GitHub repo setting "Automatically delete head branches" is on (`delete_branch_on_merge: true`, verified via the API), so a merged PR's head branch is deleted by GitHub; no hook is built for the rule (user: "This would avoid the need for a hook").

**Removed**
- Seven merged remote branches (`wb-07` to `wb-13`) and thirteen merged local ones (`wb-01` to `wb-13`).

Summary: Project only: the branch-pruning rule is recorded, the repo deletes merged head branches itself, and the old merged branches are gone. (2026-10-20)
