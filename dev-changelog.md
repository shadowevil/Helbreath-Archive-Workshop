## The Workbench has automated tests

### Project

**Added**
- `src/Hba.Workbench.Tests`, an xUnit project in `Workshop.sln` run by `dotnet test Workshop.sln` (21 tests, all passing): `KeyStore` (ids never reused, duplicate bytes, key length, default names, fingerprint, copy-on-add, rename/remove, recent-use order, `Changed`), `DestPath` (blank, invalid, relative and trailing-separator refusals with their messages, parent creation) and an Hba.Core smoke set (plain and encrypted save/open round trips, a wrong key failing the payload read, read after `Unload`), with fixtures generated in the test (WB-0039).
- Ticket WB-0042: adopt hba-lib's `Archive.PeekHeader` and, once HBA-0054 lands, `Archive.VerifyKey` / `WrongKeyException` in place of the hand-rolled header read and wrong-key probe.

**Changed**
- `Hba.Workbench.csproj` gives `InternalsVisibleTo` to `Hba.Workbench.Tests`; `.claude/docs/team_workflow.md` step 6 runs `dotnet test Workshop.sln` at integration.
- WB-0041 closed: hba-lib's HBA-0056 (`Entry.Raw` never returns null under a concurrent `Unload`) verified at hba-lib f86e470, building with 0 warnings and 0 errors.
- WB-0038 closed as wont_do on measurement: a 25,000-entry archive opens in 75-100 ms with the eager tree build, flat or nested, and the UI stall does not grow with folder size.

Summary: Project only: a test project for the window-free logic and Hba.Core round trips, run at integration; the lazy-tree ticket closed on measured numbers. (2026-10-31)
