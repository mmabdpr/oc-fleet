# Terminal board: tags and tag filters

The terminal board shows each task's tags and can narrow the board by tag.
Tags are set when a task is created or refined; the terminal board only reads
them. Filters are view state: changing a filter never writes to the board and
is not saved between sessions.

## Tag chips

A card that has tags shows one extra row of chips such as `#ui #core`. When the
tags do not fit the card width, the remaining ones are summarized as `+N`
(for example `#ui #core +3`). Cards without tags show no chip row. Boards from
older engines that send no tags behave as if every card were untagged.

## Filtering by tag

| Key | Filter | Scope |
| --- | --- | --- |
| `g` | Board tags | Every lane |
| `f` | Lane tags | The focused lane (for the combined view, the lane of the selected card) |

Each key opens a prompt that lists the current tags. Enter tags separated by
spaces or commas; a leading `#` and letter case are ignored. Submit an empty
value to clear the filter, or cancel the prompt to keep the current one.

- A card is shown only when it has **every** tag in the filter.
- The board filter and a lane filter combine: a card must satisfy both.
- Cards without tags are hidden whenever a tag filter is active.
- The `/` text filter also matches tags and combines with tag filters.
- The `[ tags ]` button in the header does the same as `g` and shows the
  active board tags.

The footer lists the keys (`g board tags · f lane tags`).

## Visual checks

The terminal visual suite keeps reviewed text and screenshot baselines of a
tagged board at 150x45: the tag chips with a `+N` summary, the board-wide tag
filter, and the lane tag filter. The suite runs only in the selected test VM:

```sh
bash scripts/oc-fleet-vm.sh run --suite visual
```

See [the visual regression guide](testing-visual-regression.md) for how to
review and update baselines.

## Settings

`/fleet settings` (alias `/fleet models`) opens the per-role model and effort
settings. See [Model and effort selection](MODEL_SELECTION.md#settings-view).
