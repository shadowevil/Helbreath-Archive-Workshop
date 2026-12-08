# MCP guide: frames, pivots, authoring (sections 5 and 6)

Part of the HBA Workbench MCP agent guide; index: [hba-workbench-mcp.md](../hba-workbench-mcp.md).

## 5. Notes & gotchas (frames and pivots)

- **Frame edits target the current sheet.** They go through the live editor, so select the spritesheet
  first; the correct archive is marked dirty automatically.
- **Pivot convention (load-bearing).** A pivot is the **signed offset from the draw anchor to the
  frame's TOP-LEFT**, screen-Y down: the consumer blits at `dest = anchor + pivot`, so *above* the
  anchor is **negative**. For a multi-frame effect the pivots **are** the motion path — they are not
  cosmetic. Stated in the descriptions of `get_frames`, `update_frame`, `center_pivot`,
  `center_all_pivots` and `distribute_pivots`.
- **Pixel-perfect alignment.** The animation preview's **Guides** overlay (pixel grid + a crosshair
  through the pivot anchor) is the fast **visual** check — toggle it with `view_animation guides:true`
  or `animation_control guides_on`. For the **numeric ground truth**, measure the raw sprite pixels
  yourself (extract the sheet and analyse it): the preview auto-fits and integer-zooms, so screenshots
  are for spotting issues, not sub-pixel measurement.

- **Frame data in and out is explicit.** Copying (`copy_entry`, `copy_frame`) puts only a bitmap on the
  clipboard; the frame table goes there only via `copy_frames_json`. Extract writes a `.frames.json`
  sidecar only with `framesJson:true` (the sidecar name is the image's name minus its extension, plus
  `.frames.json`). `add_file` / `replace_entry` read frame data only when given `framesJsonFile`; a bad
  JSON refuses the whole call and changes nothing. The clipboard tools are **Full** mode (they write the
  user's system clipboard, and `get_clipboard` reads it back). `get_clipboard` returns text, its length and
  its hash only when the Workbench made the copy; text another app put there is reported as
  `textWithheld:true` and nothing else about it.

## 6. Authoring an effect's pivots (`distribute_pivots`)

The core authoring operation for a multi-frame effect is *"make this animation travel smoothly from
here to there"*. `distribute_pivots` does it in one call.

**It interpolates a reference POINT on each frame, not the raw pivot.** That distinction is the whole
point: the pivot is the frame's *top-left* offset, and these sheets are tight crops of varying size,
so lerping the pivot directly makes a taller frame sit higher at the same intended position — exactly
the jitter you are removing. `anchor` picks which point rides the line: `centre`, `bottom` or `top`.

Per frame *i* of *n*:

    t       = i / (n - 1)                        # n == 1 -> t = 0
    refY    = fromY + (toY - fromY) * t
    pivotY  = round(refY - h * k)                # k = 0.5 centre | 1.0 bottom | 0.0 top

    horizontal "centre"   -> pivotX = -(w / 2) per frame
               "constant" -> pivotX = constantX for every frame (constantX required)
               "keep"     -> pivotX untouched
    fromX/toX, if given, drive pivotX the same way (referenced to the frame's centre column)
    and "horizontal" is ignored.

**Rounding:** `Math.Round` half-to-**even**, identical to `center_pivot`/`center_all_pivots`, so the
tools always agree. On an odd width the half-pixel tie goes to the **even** value, which means it
alternates rather than always rounding the same way: `w=21 -> -10`, `w=23 -> -12`, `w=25 -> -12`,
`w=45 -> -22`. Don't pre-compute a pivot table from a "round up" assumption — read the frame table
the call returns.

**A vortex rising from the caster's feet to above their head** (nominal body height 80px):

```json
{ "path": "sprites/effects/energy_ball_3", "anchor": "centre", "fromY": 2, "toY": -65, "horizontal": "centre" }
```

Frame 0's centre lands exactly on `+2` (the ground line) and frame 14's on `-65`, clearing an 80px
head; the centre rises in even ~4.8px steps. Verify it with
`view_animation { trail: true, referenceHeight: 80 }` — the trail composites the whole path into one
image and the reference draws the body the effect has to clear.

**A plume growing upward from a fixed base** rather than travelling:

```json
{ "anchor": "bottom", "fromY": 0, "toY": 0, "horizontal": "centre" }
```

Every frame's *bottom* edge is pinned to the anchor regardless of its height, so the art grows upward
off the ground instead of drifting.

**Auditing what still needs authoring:** `list_entries { includeFrames: true }` returns every sheet's
frame table in one call (~0.2s for a 150-sheet archive), so "which effects are still at 0,0" is a
single request plus a filter.
