/* global module */

// Owned view adapter over the unowned @opencode/ui node constructors. View
// code renders only the projected board read model and forwards user events to
// controller handlers; it never reads storage or mutates board state.

const DEFAULT_LAYOUT = Object.freeze({ columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })

function layoutOf(model) {
    return model.layout || DEFAULT_LAYOUT
}

function txt(ui, key, content, size, color, extra) {
    return ui.text(content, { key, size, color, wrap: true, shrink: true, minW: 0, ...extra })
}

function blockTxt(ui, key, content, size, color, extra) {
    return txt(ui, key, content, size, color, { w: "full", ...extra })
}

// A bordered chip around blank text renders as an empty rectangle, so the
// whole chip is omitted unless its value has visible text.
function badge(ui, name, id, value, color) {
    if (typeof value !== "string" || value.trim() === "") return null
    return ui.row(
        {
            key: `fleet-card-badge-${name}-${id}`,
            minW: 0,
            shrink: true,
            gap: 0,
            pad: 2,
            border: "border-weak",
            radius: 3,
            align: "center",
        },
        [txt(ui, `fleet-card-${name}-${id}`, value, 10, color)],
    )
}

function headingTxt(ui, key, content) {
    return blockTxt(ui, key, content, 13, "text-base", { weight: 600 })
}

function btn(ui, view, key, label, variant, disabled, loading, onPress, extra) {
    return ui.button({
        key,
        text: label,
        variant,
        size: "small",
        shrink: true,
        minW: 0,
        disabled,
        loading,
        onPress: view.Handler(onPress),
        ...extra,
    })
}

// Shared dialog body: the single vertical scroller for every plugin-owned
// dialog page. Host dialogs of size large/x-large are a fixed-height frame with
// no scroll option, so the body must fill the frame (h full, minH 0) and clip
// and scroll its own overflow. Pages are built through this wrapper so new
// dialogs scroll by construction.
function dialogBody(ui, props, children, pinned) {
    const frame = { w: "full", h: "full", minW: 0, minH: 0, shrink: true, clip: true }
    // The scroller takes keyboard focus so the arrows, Page Up/Down, Home and End
    // scroll it without a pointer.
    if (!pinned) return ui.col({ ...frame, scrollY: true, focusable: true, ...props }, children)
    // Pinned children (title, actions) stay outside the scroller so they remain
    // visible while the page content scrolls underneath.
    const { gap, key, ...outer } = props
    return ui.col({ ...frame, ...outer, key, gap }, [
        ...pinned,
        ui.col(
            {
                key: `${key}-body`,
                w: "full",
                grow: 1,
                minH: 0,
                minW: 0,
                shrink: true,
                clip: true,
                scrollY: true,
                focusable: true,
                gap,
            },
            children,
        ),
    ])
}

function headerRow(ui, model) {
    const children = [
        txt(ui, "fleet-title", "Fleet board", 18, "text-base", { weight: 600 }),
        txt(ui, "fleet-directory", model.directory || "No workspace", 12, "text-weak"),
    ]
    if (model.counts) {
        children.push(txt(ui, "fleet-counts", model.counts, 12, model.paused ? "status-danger" : "text-base"))
    }
    return ui.row(
        { key: "fleet-header", w: "full", minW: 0, shrink: true, gap: 8, align: "center", wrap: true },
        children,
    )
}

function diagnosticsRow(ui, model) {
    const children = []
    if (model.load) children.push(txt(ui, "fleet-load", model.load, 11, "text-weak"))
    if (model.tick) children.push(txt(ui, "fleet-tick-line", model.tick, 11, "text-weak"))
    if (model.versionLabel) children.push(txt(ui, "fleet-version", model.versionLabel, 11, "text-weak"))
    if (children.length === 0) return null
    return ui.row(
        { key: "fleet-diagnostics", w: "full", minW: 0, shrink: true, gap: 8, align: "center", wrap: true },
        children,
    )
}

function actionRows(ui, view, model, handlers) {
    const disabled = !model.canAct
    const actions = [
        btn(ui, view, "fleet-refresh", "Refresh", "ghost", false, model.refreshing, handlers.refresh),
        btn(ui, view, "fleet-switch-view", model.viewLabel, "ghost", model.viewForced, false, handlers.switchView),
        btn(ui, view, "fleet-run", "Run tick", "contrast", disabled, model.busy, handlers.tick),
        btn(
            ui,
            view,
            "fleet-pause",
            model.paused ? "Resume" : "Pause",
            "neutral",
            disabled,
            false,
            model.paused ? handlers.resume : handlers.pause,
        ),
        btn(
            ui,
            view,
            "fleet-restart-loop",
            "Restart loop",
            "neutral",
            disabled || model.restarting,
            model.restarting,
            handlers.restartLoop,
        ),
        btn(ui, view, "fleet-add", "Add task", "neutral", disabled, false, handlers.add),
        btn(ui, view, "fleet-fleet-actions", "Fleet actions", "ghost", disabled, false, handlers.fleetActions),
        btn(
            ui,
            view,
            "fleet-search",
            model.filterActive ? "Change filter…" : "Filter tasks…",
            "ghost",
            disabled,
            false,
            handlers.search,
        ),
    ]
    return ui.row({ key: "fleet-actions", w: "full", minW: 0, shrink: true, gap: 8, wrap: true }, actions)
}

function sortControlsRow(ui, view, model, handlers) {
    const children = [
        txt(ui, "fleet-sort-controls-label", "Sort columns", 12, "text-weak"),
        ui.button({
            key: "fleet-sort-link",
            text: model.syncLabel,
            variant: "ghost",
            size: "small",
            shrink: true,
            minW: 0,
            disabled: false,
            loading: false,
            pressed: model.sync,
            onPress: view.Handler(handlers.toggleSync),
        }),
    ]
    if (model.showTagControls) {
        children.push(
            btn(ui, view, "fleet-tag-filter", model.boardTagLabel, "ghost", false, false, handlers.chooseBoardTags),
        )
    }
    return ui.row(
        { key: "fleet-sort-controls", w: "full", minW: 0, shrink: true, gap: 8, align: "center", wrap: true },
        children,
    )
}

function statusLines(ui, view, model, handlers) {
    const children = []
    if (model.error) {
        children.push(
            ui.row({ key: "fleet-error", w: "full", minW: 0, shrink: true, gap: 8, align: "center", wrap: true }, [
                txt(ui, "fleet-error-text", model.error, 12, "status-danger", { grow: 1 }),
                btn(ui, view, "fleet-retry", "Retry", "ghost", false, false, handlers.refresh),
            ]),
        )
    }
    if (model.filterActive) {
        children.push(
            ui.row(
                { key: "fleet-filter-status", w: "full", minW: 0, shrink: true, gap: 8, align: "center", wrap: true },
                [
                    txt(ui, "fleet-filter-query", `Filter: ${model.filterQuery}`, 12, "text-base", { weight: 600 }),
                    txt(ui, "fleet-filter-count", model.filterCountText, 12, "text-weak"),
                    btn(ui, view, "fleet-clear-filter", "Clear filter", "ghost", false, false, handlers.clearFilter),
                ],
            ),
        )
    }
    if (!model.missing && (model.refreshing || model.loading)) {
        children.push(
            ui.row({ key: "fleet-loading", w: "full", minW: 0, shrink: true, gap: 8, align: "center", wrap: true }, [
                txt(ui, "fleet-loading-text", model.loadingText, 12, "text-weak"),
            ]),
        )
    }
    if (model.notice) children.push(blockTxt(ui, "fleet-notice", model.notice, 12, "text-weak"))
    return children
}

function columnNode(ui, view, column, handlers, layout, showTagControls) {
    const headerChildren = [txt(ui, `fleet-column-title-${column.id}`, column.title, 13, "text-base", { weight: 600 })]
    if (showTagControls) {
        headerChildren.push(
            btn(ui, view, `fleet-tag-${column.id}`, column.tagLabel, "ghost", false, false, () =>
                handlers.chooseColumnTags(column.id),
            ),
        )
    }
    headerChildren.push(
        btn(ui, view, `fleet-sort-${column.id}`, column.sortLabel, "ghost", false, false, () =>
            handlers.chooseSort(column.id),
        ),
    )
    if (column.hasSort) {
        headerChildren.push(
            btn(ui, view, `fleet-sort-flip-${column.id}`, column.direction, "ghost", false, false, () =>
                handlers.flipSort(column.id),
            ),
        )
    }
    headerChildren.push(txt(ui, `fleet-column-count-${column.id}`, column.countText, 12, "text-base"))
    const header = ui.row(
        {
            key: `fleet-column-header-${column.id}`,
            w: "full",
            minW: 0,
            shrink: true,
            gap: 4,
            align: "center",
            wrap: false,
        },
        headerChildren,
    )
    const children = []
    if (column.loading) {
        children.push(
            blockTxt(ui, `fleet-column-loading-${column.id}`, "loading…", 12, "text-weak", {
                textAlign: "center",
            }),
        )
    }
    if (column.empty) {
        children.push(
            blockTxt(
                ui,
                `fleet-empty-${column.id}`,
                column.emptyText,
                12,
                column.error ? "status-danger" : "text-weak",
                { textAlign: "center" },
            ),
        )
    }
    for (const item of column.items) {
        const cardChildren = [
            blockTxt(ui, `fleet-card-title-${item.id}`, item.title, 13, "text-base", { weight: 600 }),
            ui.row(
                {
                    key: `fleet-card-top-${item.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 4,
                    align: "center",
                    wrap: true,
                },
                [
                    txt(ui, `fleet-card-id-${item.id}`, item.id, 11, "text-weak", { weight: 600 }),
                    ...[
                        badge(ui, "size", item.id, item.size, "text-weak"),
                        badge(ui, "risk", item.id, item.risk, item.riskTone),
                        badge(ui, "priority", item.id, item.priority, "text-base"),
                    ].filter(Boolean),
                ],
            ),
        ]
        if (item.tagLine) {
            cardChildren.push(
                blockTxt(ui, `fleet-card-tags-${item.id}`, item.tagLine, 11, "text-weak", { wrap: false }),
            )
        }
        if (item.flags) {
            cardChildren.push(blockTxt(ui, `fleet-card-flags-${item.id}`, item.flags, 11, "text-weak"))
        }
        if (item.blocked) {
            cardChildren.push(blockTxt(ui, `fleet-card-blocked-${item.id}`, item.blocked, 11, "status-danger"))
        }
        children.push(
            ui.col(
                {
                    key: `fleet-card-${item.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 8,
                    pad: 12,
                    border: "border-weak",
                    radius: 8,
                    focusable: true,
                    onPress: view.Handler(() => handlers.openTask(item.id)),
                },
                cardChildren,
            ),
        )
    }
    const list = ui.col(
        {
            key: `fleet-column-cards-${column.id}`,
            w: "full",
            minW: 0,
            minH: 0,
            shrink: true,
            grow: 1,
            gap: 8,
            scrollY: true,
        },
        children,
    )
    const fullWidth = layout.columnWidth === "full"
    return ui.col(
        {
            key: `fleet-column-${column.id}`,
            w: fullWidth ? "full" : layout.columnWidth,
            minW: fullWidth ? 0 : layout.columnWidth,
            h: "full",
            minH: 0,
            shrink: false,
            clip: true,
            gap: 8,
        },
        [header, list],
    )
}

function columnsNode(ui, view, model, handlers) {
    const layout = layoutOf(model)
    return ui.row(
        {
            key: "fleet-columns",
            w: "full",
            h: "full",
            minW: 0,
            minH: 0,
            shrink: true,
            gap: layout.gap,
            align: "start",
            clip: true,
            scrollX: true,
        },
        model.columns.map((column) => columnNode(ui, view, column, handlers, layout, model.showTagControls)),
    )
}

function missingNode(ui, view, model, handlers) {
    return ui.col({ key: "fleet-missing", w: "full", minW: 0, shrink: true, gap: 8, pad: 16, align: "center" }, [
        blockTxt(ui, "fleet-missing-title", "No Fleet board in this workspace", 16, "text-base", {
            textAlign: "center",
            weight: 600,
        }),
        blockTxt(ui, "fleet-missing-workspace", `Workspace: ${model.directory}`, 12, "text-weak", {
            textAlign: "center",
        }),
        blockTxt(
            ui,
            "fleet-missing-detail",
            "Fleet is not initialized in this workspace. Create a board with the fleet_init tool, then choose Check again.",
            12,
            "text-weak",
            { textAlign: "center" },
        ),
        btn(ui, view, "fleet-missing-check", "Check again", "ghost", false, false, handlers.refresh),
    ])
}

function rulesNode(ui, view, rules, handlers) {
    const children = [
        ui.row(
            {
                key: "fleet-rules-header",
                w: "full",
                minW: 0,
                shrink: true,
                gap: 8,
                align: "center",
                wrap: true,
            },
            [
                txt(ui, "fleet-rules-title", "Project rules", 13, "text-base", { weight: 600 }),
                btn(ui, view, "fleet-rules-refresh", "Refresh", "ghost", false, rules.loading, handlers.refreshRules),
                btn(ui, view, "fleet-rules-add", "Add rule", "neutral", false, false, handlers.addRule),
                btn(ui, view, "fleet-rules-review", "Review", "neutral", false, false, handlers.reviewRules),
                btn(ui, view, "fleet-rules-close", "Close", "ghost", false, false, handlers.closeRules),
            ],
        ),
    ]
    if (rules.loading) children.push(blockTxt(ui, "fleet-rules-loading", "Loading rules…", 12, "text-weak"))
    if (rules.error) children.push(blockTxt(ui, "fleet-rules-error", rules.error, 12, "status-danger"))
    if (rules.empty) children.push(blockTxt(ui, "fleet-rules-empty", "No project rules.", 12, "text-weak"))
    for (const rule of rules.rules) {
        const ruleHeader = [
            txt(ui, `fleet-rule-id-${rule.id}`, rule.id, 11, "text-weak", { weight: 600 }),
            txt(ui, `fleet-rule-title-${rule.id}`, rule.title, 13, "text-base", { weight: 600 }),
            txt(ui, `fleet-rule-meta-${rule.id}`, rule.meta, 11, "text-weak"),
        ]
        if (rule.enforcement) {
            ruleHeader.push(txt(ui, `fleet-rule-enforcement-${rule.id}`, rule.enforcement, 11, "text-weak"))
        }
        if (rule.archived) ruleHeader.push(txt(ui, `fleet-rule-archived-${rule.id}`, "archived", 11, "text-weak"))
        ruleHeader.push(
            btn(ui, view, `fleet-rule-update-${rule.id}`, "Update", "ghost", false, false, () =>
                handlers.updateRule(rule),
            ),
            btn(ui, view, `fleet-rule-archive-${rule.id}`, "Archive", "ghost", false, false, () =>
                handlers.archiveRule(rule),
            ),
        )
        const ruleChildren = [
            ui.row(
                {
                    key: `fleet-rule-header-${rule.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 6,
                    align: "center",
                    wrap: true,
                },
                ruleHeader,
            ),
            ui.row(
                {
                    key: `fleet-rule-chips-${rule.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 6,
                    align: "center",
                    wrap: true,
                },
                [txt(ui, `fleet-rule-scope-${rule.id}`, rule.scopeLabel, 11, "text-weak")],
            ),
        ]
        if (rule.check) {
            ruleChildren.push(blockTxt(ui, `fleet-rule-check-${rule.id}`, `check: ${rule.check}`, 11, "text-weak"))
        }
        if (rule.source) {
            ruleChildren.push(blockTxt(ui, `fleet-rule-source-${rule.id}`, `source: ${rule.source}`, 11, "text-weak"))
        }
        if (rule.sourceTask) {
            ruleChildren.push(
                btn(
                    ui,
                    view,
                    `fleet-rule-source-task-${rule.id}`,
                    `from ${rule.sourceTask}`,
                    "ghost",
                    false,
                    false,
                    () => handlers.openLinkedTask(rule.sourceTask),
                ),
            )
        }
        if (rule.preventionTask) {
            ruleChildren.push(
                btn(
                    ui,
                    view,
                    `fleet-rule-prevention-task-${rule.id}`,
                    `prevention ${rule.preventionTask}`,
                    "ghost",
                    false,
                    false,
                    () => handlers.openLinkedTask(rule.preventionTask),
                ),
            )
        }
        if (rule.text) ruleChildren.push(blockTxt(ui, `fleet-rule-text-${rule.id}`, rule.text, 12, "text-base"))
        children.push(
            ui.col(
                {
                    key: `fleet-rule-${rule.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 4,
                    radius: 6,
                },
                ruleChildren,
            ),
        )
    }
    return ui.col(
        {
            key: "fleet-rules-panel",
            w: "full",
            minW: 0,
            shrink: true,
            gap: 12,
        },
        children,
    )
}

function glossaryNode(ui, view, glossary, handlers) {
    const children = [
        ui.row(
            {
                key: "fleet-glossary-header",
                w: "full",
                minW: 0,
                shrink: true,
                gap: 8,
                align: "center",
                wrap: true,
            },
            [
                txt(ui, "fleet-glossary-title", "Project glossary", 13, "text-base", { weight: 600 }),
                btn(
                    ui,
                    view,
                    "fleet-glossary-refresh",
                    "Refresh",
                    "ghost",
                    false,
                    glossary.loading,
                    handlers.refreshGlossary,
                ),
                btn(ui, view, "fleet-glossary-close", "Close", "ghost", false, false, handlers.closeGlossary),
            ],
        ),
    ]
    if (glossary.loading) {
        children.push(blockTxt(ui, "fleet-glossary-loading", "Loading glossary…", 12, "text-weak"))
    }
    if (glossary.error) children.push(blockTxt(ui, "fleet-glossary-error", glossary.error, 12, "status-danger"))
    if (glossary.empty) {
        children.push(blockTxt(ui, "fleet-glossary-empty", "No glossary terms recorded.", 12, "text-weak"))
    }
    glossary.terms.forEach((entry, index) => {
        const termChildren = [
            blockTxt(ui, `fleet-glossary-term-${index}-term`, entry.term, 13, "text-base", { weight: 600 }),
            blockTxt(ui, `fleet-glossary-term-${index}-definition`, entry.definition, 12, "text-base"),
        ]
        if (entry.avoid) {
            termChildren.push(blockTxt(ui, `fleet-glossary-term-${index}-avoid`, entry.avoid, 11, "text-weak"))
        }
        children.push(
            ui.col(
                {
                    key: `fleet-glossary-term-${index}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 4,
                    radius: 6,
                },
                termChildren,
            ),
        )
    })
    return ui.col(
        {
            key: "fleet-glossary-panel",
            w: "full",
            minW: 0,
            shrink: true,
            gap: 12,
        },
        children,
    )
}

// Page order. "@" names a metadata group; the rest are section keys.
const DETAIL_ORDER = Object.freeze([
    "blocked",
    "description",
    "@task",
    "dependencies",
    "children",
    "reviews",
    "verification",
    "@timeline",
    "@code",
    "@tracking",
    "delivery",
    "sync",
    "acceptance",
    "checkpoint",
    "events",
])

// An empty text node has no height, so a blank line keeps one space.
function lineTxt(ui, key, line, extra) {
    return blockTxt(ui, key, line === "" ? " " : line, 12, "text-base", extra)
}

function chipsRow(ui, chips) {
    return ui.row(
        { key: "fleet-detail-chips", w: "full", minW: 0, gap: 6, align: "center", wrap: true },
        chips.map((chip) =>
            ui.row(
                {
                    key: `fleet-detail-chip-box-${chip.id}`,
                    minW: 0,
                    pad: 2,
                    border: "border-weak",
                    radius: 3,
                    align: "center",
                },
                [
                    txt(
                        ui,
                        chip.id === "status" ? "fleet-detail-status" : `fleet-detail-chip-${chip.id}`,
                        chip.value,
                        11,
                        chip.color,
                    ),
                ],
            ),
        ),
    )
}

function metaValue(ui, view, detail, row, handlers) {
    const key = `fleet-detail-meta-value-${row.index}`
    if (row.linkId) {
        return btn(ui, view, `fleet-detail-meta-link-${row.index}`, row.value, "ghost", false, false, () =>
            handlers.openLinkedTask(row.linkId),
        )
    }
    if (row.items && row.items.length > 0) {
        return ui.col(
            { key, minW: 0, grow: 1, shrink: true, gap: 2 },
            row.items.map((item, index) => lineTxt(ui, `fleet-detail-touch-${index}`, `• ${item}`)),
        )
    }
    const color = row.id === "risk" ? detail.riskTone : "text-base"
    return txt(ui, key, row.value, 12, color, { grow: 1 })
}

function metaGroupNodes(ui, view, detail, group, handlers) {
    return [
        ui.col(
            {
                key: `fleet-detail-meta-group-block-${group.id}`,
                w: "full",
                minW: 0,
                shrink: true,
                gap: 4,
                radius: 6,
            },
            [
                headingTxt(ui, `fleet-detail-meta-group-${group.id}`, group.title),
                ...group.rows.map((row) =>
                    ui.row({ key: `fleet-detail-meta-${row.index}`, w: "full", minW: 0, gap: 8, align: "start" }, [
                        txt(ui, `fleet-detail-meta-label-${row.index}`, row.label, 12, "text-weak", {
                            w: 130,
                            shrink: false,
                        }),
                        metaValue(ui, view, detail, row, handlers),
                    ]),
                ),
            ],
        ),
    ]
}

function checkpointNode(ui, entry, index) {
    return ui.col(
        {
            key: `fleet-detail-checkpoint-${index}`,
            w: "full",
            minW: 0,
            shrink: true,
            gap: 4,
            radius: 6,
        },
        [
            blockTxt(ui, `fleet-detail-checkpoint-time-${index}`, entry.at || "No timestamp", 11, "text-weak", {
                weight: 600,
            }),
            ...entry.lines.map((line, at) => lineTxt(ui, `fleet-detail-checkpoint-line-${index}-${at}`, line)),
        ],
    )
}

function sectionNodes(ui, view, section, handlers) {
    const heading = headingTxt(ui, `fleet-detail-section-${section.key}`, section.title)
    let body
    if (section.entries) {
        body = section.entries.map((entry, index) => checkpointNode(ui, entry, index))
    } else if (section.links) {
        body = section.links.map((link, index) =>
            btn(
                ui,
                view,
                `fleet-detail-link-${section.key}-${index}`,
                `${link.id} · ${link.title} (${link.status})`,
                "ghost",
                false,
                false,
                () => handlers.openLinkedTask(link.id),
            ),
        )
    } else {
        body = section.lines.map((line, index) => lineTxt(ui, `fleet-detail-line-${section.key}-${index}`, line))
    }
    return [
        ui.col(
            {
                key: `fleet-detail-section-block-${section.key}`,
                w: "full",
                minW: 0,
                shrink: true,
                gap: 4,
                radius: 6,
            },
            [heading, ...body],
        ),
    ]
}

function detailNode(ui, view, detail, handlers) {
    const action = (key, label, disabled, loading, onPress) =>
        btn(ui, view, key, label, "ghost", disabled, loading, onPress, { shrink: false })
    // One row that never wraps: the title takes the free width and wraps inside
    // it, so a long title cannot push an action onto its own line.
    const pinned = [
        ui.row({ key: "fleet-detail-header", w: "full", minW: 0, gap: 8, align: "center" }, [
            txt(ui, "fleet-detail-title", detail.title, 16, "text-base", { weight: 600, grow: 1 }),
            action("fleet-detail-back", "Back", !detail.canBack, false, handlers.backDetail),
            action("fleet-detail-refresh", "Refresh", false, detail.loading, handlers.refreshDetail),
            action("fleet-detail-close", "Close", false, false, handlers.closeDetail),
        ]),
    ]
    const children = []
    if (detail.loading) children.push(blockTxt(ui, "fleet-detail-loading", "Loading task…", 12, "text-weak"))
    if (detail.error) children.push(blockTxt(ui, "fleet-detail-error", detail.error, 12, "status-danger"))
    if (detail.chips.length > 0) children.push(chipsRow(ui, detail.chips))
    if (detail.reviewSummary) {
        children.push(blockTxt(ui, "fleet-detail-review-summary", detail.reviewSummary, 12, "text-weak"))
    }
    const sections = new Map(detail.sections.map((section) => [section.key, section]))
    const groups = new Map(detail.metaGroups.map((group) => [`@${group.id}`, group]))
    for (const key of DETAIL_ORDER) {
        const group = groups.get(key)
        const section = sections.get(key)
        if (group) children.push(...metaGroupNodes(ui, view, detail, group, handlers))
        if (section) children.push(...sectionNodes(ui, view, section, handlers))
    }
    const attachmentChildren = [
        ui.row(
            {
                key: "fleet-attachments-header",
                w: "full",
                minW: 0,
                shrink: true,
                gap: 8,
                align: "center",
                wrap: true,
            },
            [
                headingTxt(ui, "fleet-detail-section-attachments", "Attachments"),
                btn(ui, view, "fleet-attachment-add", "Add attachment", "ghost", false, false, handlers.addAttachment),
            ],
        ),
    ]
    for (const attachment of detail.attachments) {
        attachmentChildren.push(
            ui.row(
                {
                    key: `fleet-attachment-${attachment.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 6,
                    align: "center",
                    wrap: true,
                },
                [
                    txt(ui, `fleet-attachment-name-${attachment.id}`, attachment.displayName, 12, "text-base", {
                        weight: 600,
                    }),
                    txt(
                        ui,
                        `fleet-attachment-meta-${attachment.id}`,
                        `${attachment.mediaType} · ${attachment.sizeLabel}`,
                        11,
                        "text-weak",
                    ),
                    txt(ui, `fleet-attachment-path-${attachment.id}`, attachment.storagePath, 11, "text-weak"),
                    btn(ui, view, `fleet-attachment-open-${attachment.id}`, "Open", "ghost", false, false, () =>
                        handlers.openAttachment(attachment),
                    ),
                    btn(ui, view, `fleet-attachment-remove-${attachment.id}`, "Remove", "ghost", false, false, () =>
                        handlers.removeAttachment(attachment),
                    ),
                ],
            ),
        )
    }
    children.push(
        ui.col(
            { key: "fleet-detail-attachments-block", w: "full", minW: 0, shrink: true, gap: 4, radius: 6 },
            attachmentChildren,
        ),
    )
    if (detail.trail.length > 0) {
        children.push(
            ui.row(
                { key: "fleet-detail-trail", w: "full", minW: 0, shrink: true, gap: 4, wrap: true },
                detail.trail.map((link, index) =>
                    btn(
                        ui,
                        view,
                        `fleet-detail-trail-${index}`,
                        `${link.id} · ${link.title}`,
                        "ghost",
                        false,
                        false,
                        () => handlers.jumpDetail(link.id, index),
                    ),
                ),
            ),
        )
    }
    return dialogBody(
        ui,
        {
            key: "fleet-detail",
            gap: 12,
            pad: 12,
        },
        children,
        pinned,
    )
}

function renderBoard(ui, view, model, handlers) {
    return view.Memo("fleet-panel", model.version, () => {
        const children = [headerRow(ui, model), actionRows(ui, view, model, handlers)]
        const diagnostics = diagnosticsRow(ui, model)
        if (diagnostics) children.push(diagnostics)
        children.push(...statusLines(ui, view, model, handlers))
        if (model.missing) children.push(missingNode(ui, view, model, handlers))
        else if (model.glossary) children.push(glossaryNode(ui, view, model.glossary, handlers))
        else if (model.rules) children.push(rulesNode(ui, view, model.rules, handlers))
        else {
            children.push(sortControlsRow(ui, view, model, handlers))
            if (model.scrollCue) {
                children.push(txt(ui, "fleet-scroll-cue", "Scroll sideways for more columns", 11, "text-weak"))
            }
            children.push(columnsNode(ui, view, model, handlers))
        }
        const pad = model.compact ? 12 : 16
        return dialogBody(ui, { key: "fleet-panel", pad, gap: 12 }, children)
    })
}

function renderTaskDetail(ui, view, model, handlers) {
    if (!model.detail) return null
    return view.Memo("fleet-task-detail", model.version, () => detailNode(ui, view, model.detail, handlers))
}

// Long plain text (repository context, rules, sync plan, postmortems) shown in
// a plugin-owned page because host alerts cannot scroll their body. The title
// and Close action stay pinned above the one scrolling body.
function renderTextDialog(ui, view, data, handlers) {
    const title = typeof data.title === "string" ? data.title : ""
    const lines = (typeof data.body === "string" ? data.body : "").split("\n")
    const pinned = [
        ui.row({ key: "fleet-text-header", w: "full", minW: 0, gap: 8, align: "center" }, [
            txt(ui, "fleet-text-title", title, 16, "text-base", { weight: 600, grow: 1 }),
            btn(ui, view, "fleet-text-close", "Close", "neutral", false, false, handlers.close),
        ]),
    ]
    const children = lines.map((line, index) =>
        blockTxt(ui, `fleet-text-line-${index}`, line === "" ? " " : line, 12, "text-base"),
    )
    return dialogBody(ui, { key: "fleet-text", gap: 8, pad: 12 }, children, pinned)
}

module.exports = { renderBoard, renderTaskDetail, renderTextDialog }
