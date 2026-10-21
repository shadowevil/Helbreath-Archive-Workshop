## The ticket system moves to 1.3.0, with numbered tags

### Project

**Changed**
- Ticket system 1.2.2 -> 1.3.0 (Ticket Master's release `tickets-v1.3.0`, WB-0035), by its guide `docs/upgrading/1.2.x-to-1.3.0.md`: `tickets.py`, `serve.py`, `app.js` and `style.css` replaced, `author.py` added; icons and `lib/` kept; `release.py identify` reports 15 of 15 product files matching 1.3.0, the skill settings-only.
- `tags.json` is a numbered tag store (format 2, 18 tags, `next_id` 19) and all 35 tickets hold tag ids (92 values converted by `author.py --convert-all`); per-tag ticket counts are identical before and after, and `validate` passes with no warning.
- `ticket.schema.json` takes the release's `properties.tags` node only (ids or names); our enums and formatting are unchanged.
- `.claude/docs/tickets.md` takes the 1.3.0 rows and the "Tags, tag groups and `author.py`" subsection into sects. 1-4, keeping our section numbers and sects. 5-8; the `tickets` skill is the 1.3.0 skill with our Settings rows (reviewed read-only before install).
- `.gitignore` ignores `.claude/tickets/tags.json.lock`.

Summary: Project only: the ticket tool, store, schema, rules doc and skill are on ticket system 1.3.0, with every ticket's tags converted to ids and no tag lost. (2026-10-21)
