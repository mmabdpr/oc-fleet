/* global module */

// Owned view adapter over the unowned @opencode/ui node constructors. View
// code renders only the projected board read model and forwards user events to
// controller handlers; it never reads storage or mutates board state.

function createView(tokens) {
    const DEFAULT_LAYOUT = Object.freeze({ columnWidth: "full", gap: 12, width: 0, visibleColumns: 1 })

    // Reviewed Fleet board type, spacing, radius, target, state, and color tokens
    // injected from the pure board model by the host composition root.
    const TYPE = Object.freeze({
        body: tokens.typography.body.size,
        meta: tokens.typography.meta.size,
        header: tokens.typography.header.size,
        detailTitle: tokens.typography.detailTitle.size,
        columnTitle: tokens.typography.columnTitle.size,
        cardTitle: tokens.typography.cardTitle.size,
        sectionTitle: tokens.typography.sectionTitle.size,
    })
    const LINE_HEIGHTS = tokens.type.lineHeights
    const SPACE = tokens.spacing
    const TOOLBAR_GAP = SPACE.xs
    const RADIUS = tokens.radius
    const TARGETS = tokens.targets

    function uiFor(ui, touchTargets) {
        const minH = touchTargets ? TARGETS.touch : TARGETS.desktop
        const minW = touchTargets ? TARGETS.touch : 0
        return {
            col: (...args) => ui.col(...args),
            row: (...args) => ui.row(...args),
            text: (...args) => ui.text(...args),
            button: (props, ...rest) => ui.button({ ...props, minH, minW }, ...rest),
        }
    }

    function layoutOf(model) {
        return model.layout || DEFAULT_LAYOUT
    }

    function txt(ui, key, content, size, color, extra) {
        return ui.text(content, {
            key,
            size,
            lineHeight: LINE_HEIGHTS[size],
            color,
            wrap: true,
            shrink: true,
            minW: 0,
            ...extra,
        })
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
                pad: SPACE.xs,
                border: "border-weak",
                radius: RADIUS.chip,
                align: "center",
            },
            [txt(ui, `fleet-card-${name}-${id}`, value, TYPE.meta, color)],
        )
    }

    function headingTxt(ui, key, content) {
        return blockTxt(ui, key, content, TYPE.sectionTitle, "text-weak", { weight: 600 })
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
            minH: TARGETS.desktop,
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
            txt(ui, "fleet-title", "Fleet board", TYPE.header, "text-base", { weight: 600 }),
            txt(ui, "fleet-directory", model.directory || "No workspace", TYPE.meta, "text-weak"),
        ]
        if (model.counts) {
            children.push(
                txt(ui, "fleet-counts", model.counts, TYPE.meta, model.paused ? "status-danger" : "text-base"),
            )
        }
        children.push(
            txt(ui, "fleet-loop-status", model.loopStatus, TYPE.meta, model.paused ? "status-warn" : "text-weak"),
        )
        return ui.row(
            { key: "fleet-header", w: "full", minW: 0, shrink: true, gap: SPACE.sm, align: "center", wrap: true },
            children,
        )
    }

    function diagnosticsRow(ui, model) {
        const children = []
        if (model.load) children.push(txt(ui, "fleet-load", model.load, TYPE.meta, "text-weak"))
        if (model.tick) children.push(txt(ui, "fleet-tick-line", model.tick, TYPE.meta, "text-weak"))
        if (model.versionLabel) children.push(txt(ui, "fleet-version", model.versionLabel, TYPE.meta, "text-weak"))
        if (children.length === 0) return null
        return ui.row(
            { key: "fleet-diagnostics", w: "full", minW: 0, shrink: true, gap: SPACE.sm, align: "center", wrap: true },
            children,
        )
    }

    function actionRows(ui, view, model, handlers) {
        const disabled = !model.canAct
        const action = (key, label, variant, isDisabled, loading, onPress) =>
            btn(ui, view, key, label, variant, isDisabled, loading, onPress)
        const actions = [
            action("fleet-refresh", "Refresh", "ghost", false, model.refreshing, handlers.refresh),
            action("fleet-switch-view", model.viewLabel, "ghost", model.viewForced, false, handlers.switchView),
            action("fleet-run", "Run tick", "contrast", disabled, model.busy, handlers.tick),
            action(
                "fleet-pause",
                model.paused ? "Resume" : "Pause",
                "neutral",
                disabled,
                false,
                model.paused ? handlers.resume : handlers.pause,
            ),
            action(
                "fleet-restart-loop",
                "Restart loop",
                "neutral",
                disabled || model.restarting,
                model.restarting,
                handlers.restartLoop,
            ),
            action("fleet-add", "Add task", "neutral", disabled, false, handlers.add),
            action("fleet-fleet-actions", "Fleet actions", "ghost", disabled, false, handlers.fleetActions),
            action(
                "fleet-search",
                model.filterActive ? "Change filter…" : "Filter tasks…",
                "ghost",
                disabled,
                false,
                handlers.search,
            ),
        ]
        return ui.row({ key: "fleet-actions", w: "full", minW: 0, shrink: true, gap: TOOLBAR_GAP, wrap: true }, actions)
    }

    function sortControlsRow(ui, view, model, handlers) {
        const children = [
            txt(ui, "fleet-sort-controls-label", "Sort columns", TYPE.meta, "text-weak"),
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
                minH: TARGETS.desktop,
                onPress: view.Handler(handlers.toggleSync),
            }),
        ]
        if (model.showTagControls) {
            children.push(
                btn(ui, view, "fleet-tag-filter", model.boardTagLabel, "ghost", false, false, handlers.chooseBoardTags),
            )
        }
        return ui.row(
            {
                key: "fleet-sort-controls",
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.sm,
                align: "center",
                wrap: true,
            },
            children,
        )
    }

    function statusLines(ui, view, model, handlers) {
        const children = []
        if (model.error) {
            children.push(
                ui.row(
                    {
                        key: "fleet-error",
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.sm,
                        align: "center",
                        wrap: true,
                    },
                    [
                        txt(ui, "fleet-error-text", model.error, TYPE.body, "status-danger", { grow: 1 }),
                        btn(ui, view, "fleet-retry", "Retry", "ghost", false, false, handlers.refresh),
                    ],
                ),
            )
        }
        if (model.filterActive) {
            children.push(
                ui.row(
                    {
                        key: "fleet-filter-status",
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.sm,
                        align: "center",
                        wrap: true,
                    },
                    [
                        txt(ui, "fleet-filter-query", `Filter: ${model.filterQuery}`, TYPE.body, "text-base", {
                            weight: 600,
                        }),
                        txt(ui, "fleet-filter-count", model.filterCountText, TYPE.meta, "text-weak"),
                        btn(
                            ui,
                            view,
                            "fleet-clear-filter",
                            "Clear filter",
                            "ghost",
                            false,
                            false,
                            handlers.clearFilter,
                        ),
                    ],
                ),
            )
        }
        if (!model.missing && (model.refreshing || model.loading)) {
            children.push(
                ui.row(
                    {
                        key: "fleet-loading",
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.sm,
                        align: "center",
                        wrap: true,
                    },
                    [txt(ui, "fleet-loading-text", model.loadingText, TYPE.body, "text-weak")],
                ),
            )
        }
        if (model.notice) children.push(blockTxt(ui, "fleet-notice", model.notice, TYPE.body, "text-weak"))
        return children
    }

    function columnNode(ui, view, column, handlers, layout, showTagControls) {
        const headerChildren = [
            txt(ui, `fleet-column-title-${column.id}`, column.title, TYPE.columnTitle, "text-base", { weight: 600 }),
        ]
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
        headerChildren.push(txt(ui, `fleet-column-count-${column.id}`, column.countText, TYPE.meta, "text-base"))
        const header = ui.row(
            {
                key: `fleet-column-header-${column.id}`,
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.xs,
                align: "center",
                wrap: false,
            },
            headerChildren,
        )
        const children = []
        if (column.loading) {
            children.push(
                blockTxt(ui, `fleet-column-loading-${column.id}`, "loading…", TYPE.body, "text-weak", {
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
                    TYPE.body,
                    column.error ? "status-danger" : "text-weak",
                    { textAlign: "center" },
                ),
            )
        }
        for (const item of column.items) {
            const cardChildren = [
                blockTxt(ui, `fleet-card-title-${item.id}`, item.title, TYPE.cardTitle, "text-base", { weight: 600 }),
                ui.row(
                    {
                        key: `fleet-card-top-${item.id}`,
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.sm,
                        align: "center",
                        wrap: true,
                    },
                    [
                        txt(ui, `fleet-card-id-${item.id}`, item.id, TYPE.meta, "text-weak", { weight: 600 }),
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
                    blockTxt(ui, `fleet-card-tags-${item.id}`, item.tagLine, TYPE.meta, "text-weak", { wrap: false }),
                )
            }
            if (item.flags) {
                cardChildren.push(blockTxt(ui, `fleet-card-flags-${item.id}`, item.flags, TYPE.meta, "text-weak"))
            }
            if (item.blocked) {
                cardChildren.push(
                    blockTxt(ui, `fleet-card-blocked-${item.id}`, item.blocked, TYPE.meta, "status-danger"),
                )
            }
            children.push(
                ui.col(
                    {
                        key: `fleet-card-${item.id}`,
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.xs,
                        pad: SPACE.md,
                        border: "border-weak",
                        radius: RADIUS.card,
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
                gap: SPACE.xs,
                pad: SPACE.xs,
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
                gap: SPACE.xs,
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
                minH: tokens.columnsMinHeight,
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
        return ui.col(
            { key: "fleet-missing", w: "full", minW: 0, shrink: true, gap: SPACE.sm, pad: 16, align: "center" },
            [
                blockTxt(ui, "fleet-missing-title", "No Fleet board in this workspace", TYPE.detailTitle, "text-base", {
                    textAlign: "center",
                    weight: 600,
                }),
                blockTxt(ui, "fleet-missing-workspace", `Workspace: ${model.directory}`, TYPE.meta, "text-weak", {
                    textAlign: "center",
                }),
                blockTxt(
                    ui,
                    "fleet-missing-detail",
                    "Fleet is not initialized in this workspace. Create a board with the fleet_init tool, then choose Check again.",
                    TYPE.body,
                    "text-weak",
                    { textAlign: "center" },
                ),
                btn(ui, view, "fleet-missing-check", "Check again", "ghost", false, false, handlers.refresh),
            ],
        )
    }

    function rulesNode(ui, view, rules, handlers) {
        const children = [
            ui.row(
                {
                    key: "fleet-rules-header",
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: SPACE.sm,
                    align: "center",
                    wrap: true,
                },
                [
                    txt(ui, "fleet-rules-title", "Project rules", TYPE.columnTitle, "text-base", { weight: 600 }),
                    btn(
                        ui,
                        view,
                        "fleet-rules-refresh",
                        "Refresh",
                        "ghost",
                        false,
                        rules.loading,
                        handlers.refreshRules,
                    ),
                    btn(ui, view, "fleet-rules-add", "Add rule", "neutral", false, false, handlers.addRule),
                    btn(ui, view, "fleet-rules-review", "Review", "neutral", false, false, handlers.reviewRules),
                    btn(ui, view, "fleet-rules-close", "Close", "ghost", false, false, handlers.closeRules),
                ],
            ),
        ]
        if (rules.loading) children.push(blockTxt(ui, "fleet-rules-loading", "Loading rules…", TYPE.body, "text-weak"))
        if (rules.error) children.push(blockTxt(ui, "fleet-rules-error", rules.error, TYPE.body, "status-danger"))
        if (rules.empty) children.push(blockTxt(ui, "fleet-rules-empty", "No project rules.", TYPE.body, "text-weak"))
        for (const rule of rules.rules) {
            const ruleHeader = [
                txt(ui, `fleet-rule-id-${rule.id}`, rule.id, TYPE.meta, "text-weak", { weight: 600 }),
                txt(ui, `fleet-rule-title-${rule.id}`, rule.title, TYPE.columnTitle, "text-base", { weight: 600 }),
                txt(ui, `fleet-rule-meta-${rule.id}`, rule.meta, TYPE.meta, "text-weak"),
            ]
            if (rule.enforcement) {
                ruleHeader.push(txt(ui, `fleet-rule-enforcement-${rule.id}`, rule.enforcement, TYPE.meta, "text-weak"))
            }
            if (rule.archived)
                ruleHeader.push(txt(ui, `fleet-rule-archived-${rule.id}`, "archived", TYPE.meta, "text-weak"))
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
                        gap: SPACE.sm,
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
                        gap: SPACE.xs,
                        align: "center",
                        wrap: true,
                    },
                    [txt(ui, `fleet-rule-scope-${rule.id}`, rule.scopeLabel, TYPE.meta, "text-weak")],
                ),
            ]
            if (rule.check) {
                ruleChildren.push(
                    blockTxt(ui, `fleet-rule-check-${rule.id}`, `check: ${rule.check}`, TYPE.meta, "text-weak"),
                )
            }
            if (rule.source) {
                ruleChildren.push(
                    blockTxt(ui, `fleet-rule-source-${rule.id}`, `source: ${rule.source}`, TYPE.meta, "text-weak"),
                )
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
            if (rule.text)
                ruleChildren.push(blockTxt(ui, `fleet-rule-text-${rule.id}`, rule.text, TYPE.body, "text-base"))
            children.push(
                ui.col(
                    {
                        key: `fleet-rule-${rule.id}`,
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.xs,
                        pad: SPACE.md,
                        border: "border-weak",
                        radius: RADIUS.card,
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
                gap: SPACE.lg,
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
                    gap: SPACE.sm,
                    align: "center",
                    wrap: true,
                },
                [
                    txt(ui, "fleet-glossary-title", "Project glossary", TYPE.columnTitle, "text-base", { weight: 600 }),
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
            children.push(blockTxt(ui, "fleet-glossary-loading", "Loading glossary…", TYPE.body, "text-weak"))
        }
        if (glossary.error)
            children.push(blockTxt(ui, "fleet-glossary-error", glossary.error, TYPE.body, "status-danger"))
        if (glossary.empty) {
            children.push(blockTxt(ui, "fleet-glossary-empty", "No glossary terms recorded.", TYPE.body, "text-weak"))
        }
        glossary.terms.forEach((entry, index) => {
            const termChildren = [
                blockTxt(ui, `fleet-glossary-term-${index}-term`, entry.term, TYPE.columnTitle, "text-base", {
                    weight: 600,
                }),
                blockTxt(ui, `fleet-glossary-term-${index}-definition`, entry.definition, TYPE.body, "text-base"),
            ]
            if (entry.avoid) {
                termChildren.push(
                    blockTxt(ui, `fleet-glossary-term-${index}-avoid`, entry.avoid, TYPE.meta, "text-weak"),
                )
            }
            children.push(
                ui.col(
                    {
                        key: `fleet-glossary-term-${index}`,
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.xs,
                        pad: SPACE.md,
                        border: "border-weak",
                        radius: RADIUS.card,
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
                gap: SPACE.lg,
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
        return blockTxt(ui, key, line === "" ? " " : line, TYPE.body, "text-base", extra)
    }

    function chipsRow(ui, chips) {
        return ui.row(
            { key: "fleet-detail-chips", w: "full", minW: 0, gap: SPACE.xs, align: "center", wrap: true },
            chips.map((chip) =>
                ui.row(
                    {
                        key: `fleet-detail-chip-box-${chip.id}`,
                        minW: 0,
                        pad: SPACE.xs,
                        border: "border-weak",
                        radius: RADIUS.chip,
                        align: "center",
                    },
                    [
                        txt(
                            ui,
                            chip.id === "status" ? "fleet-detail-status" : `fleet-detail-chip-${chip.id}`,
                            chip.value,
                            TYPE.meta,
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
                { key, minW: 0, grow: 1, shrink: true, gap: SPACE.xs },
                row.items.map((item, index) => lineTxt(ui, `fleet-detail-touch-${index}`, `• ${item}`)),
            )
        }
        const color = row.id === "risk" ? detail.riskTone : "text-base"
        return txt(ui, key, row.value, TYPE.meta, color, { grow: 1 })
    }

    function metaGroupNodes(ui, view, detail, group, handlers) {
        return [
            ui.col(
                {
                    key: `fleet-detail-meta-group-block-${group.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: SPACE.xs,
                    radius: RADIUS.control,
                },
                [
                    headingTxt(ui, `fleet-detail-meta-group-${group.id}`, group.title),
                    ...group.rows.map((row) =>
                        ui.row(
                            {
                                key: `fleet-detail-meta-${row.index}`,
                                w: "full",
                                minW: 0,
                                gap: SPACE.sm,
                                align: "start",
                            },
                            [
                                txt(ui, `fleet-detail-meta-label-${row.index}`, row.label, TYPE.meta, "text-weak", {
                                    w: 130,
                                    shrink: false,
                                }),
                                metaValue(ui, view, detail, row, handlers),
                            ],
                        ),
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
                gap: SPACE.xs,
                radius: RADIUS.control,
            },
            [
                blockTxt(
                    ui,
                    `fleet-detail-checkpoint-time-${index}`,
                    entry.at || "No timestamp",
                    TYPE.meta,
                    "text-weak",
                    {
                        weight: 600,
                    },
                ),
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
                    gap: SPACE.xs,
                    radius: RADIUS.control,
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
            ui.row({ key: "fleet-detail-header", w: "full", minW: 0, gap: SPACE.sm, align: "center" }, [
                txt(ui, "fleet-detail-title", detail.title, TYPE.detailTitle, "text-base", { weight: 600, grow: 1 }),
                action("fleet-detail-back", "Back", !detail.canBack, false, handlers.backDetail),
                action("fleet-detail-refresh", "Refresh", false, detail.loading, handlers.refreshDetail),
                action("fleet-detail-close", "Close", false, false, handlers.closeDetail),
            ]),
        ]
        const children = []
        if (detail.loading) children.push(blockTxt(ui, "fleet-detail-loading", "Loading task…", TYPE.body, "text-weak"))
        if (detail.error) children.push(blockTxt(ui, "fleet-detail-error", detail.error, TYPE.body, "status-danger"))
        const statusChip = detail.chips.find((chip) => chip.id === "status")
        const stages = [
            { id: "work", label: "Work", value: statusChip ? statusChip.value : "—" },
            { id: "ci", label: "CI", value: detail.ciSummary },
            { id: "review", label: "Review", value: detail.reviewSummary || "—" },
            { id: "merge", label: "Merge", value: detail.mergeSummary },
        ]
        children.push(
            ui.row(
                { key: "fleet-detail-stages", w: "full", minW: 0, shrink: true, gap: SPACE.sm, wrap: true },
                stages.map((stage) =>
                    ui.col({ key: `fleet-detail-stage-item-${stage.id}`, minW: 0, shrink: true, gap: SPACE.xs }, [
                        txt(ui, `fleet-detail-stage-${stage.id}`, stage.label, TYPE.meta, "text-weak", {
                            weight: 600,
                        }),
                        txt(ui, `fleet-detail-stage-value-${stage.id}`, stage.value, TYPE.meta, "text-base"),
                    ]),
                ),
            ),
        )
        children.push(
            ui.row(
                { key: "fleet-detail-tabs", w: "full", minW: 0, shrink: true, gap: SPACE.sm, wrap: true },
                ["Overview", "Reviews", "Activity", "Files"].map((label, index) =>
                    txt(
                        ui,
                        `fleet-detail-tab-${label.toLowerCase()}`,
                        label,
                        TYPE.body,
                        index === 0 ? "text-base" : "text-weak",
                        {
                            weight: index === 0 ? 600 : 400,
                        },
                    ),
                ),
            ),
        )
        if (detail.chips.length > 0) children.push(chipsRow(ui, detail.chips))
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
                    gap: SPACE.sm,
                    align: "center",
                    wrap: true,
                },
                [
                    headingTxt(ui, "fleet-detail-section-attachments", "Attachments"),
                    btn(
                        ui,
                        view,
                        "fleet-attachment-add",
                        "Add attachment",
                        "ghost",
                        false,
                        false,
                        handlers.addAttachment,
                    ),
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
                        gap: SPACE.xs,
                        align: "center",
                        wrap: true,
                    },
                    [
                        txt(
                            ui,
                            `fleet-attachment-name-${attachment.id}`,
                            attachment.displayName,
                            TYPE.body,
                            "text-base",
                            {
                                weight: 600,
                            },
                        ),
                        txt(
                            ui,
                            `fleet-attachment-meta-${attachment.id}`,
                            `${attachment.mediaType} · ${attachment.sizeLabel}`,
                            TYPE.meta,
                            "text-weak",
                        ),
                        txt(
                            ui,
                            `fleet-attachment-path-${attachment.id}`,
                            attachment.storagePath,
                            TYPE.meta,
                            "text-weak",
                        ),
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
                {
                    key: "fleet-detail-attachments-block",
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: SPACE.xs,
                    radius: RADIUS.control,
                },
                attachmentChildren,
            ),
        )
        if (detail.trail.length > 0) {
            children.push(
                ui.row(
                    { key: "fleet-detail-trail", w: "full", minW: 0, shrink: true, gap: SPACE.xs, wrap: true },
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
                gap: SPACE.lg,
                pad: SPACE.lg,
            },
            children,
            pinned,
        )
    }

    function renderBoard(ui, view, model, handlers) {
        ui = uiFor(ui, Boolean(model.touchTargets))
        return view.Memo("fleet-panel", model.version, () => {
            const children = [headerRow(ui, model), actionRows(ui, view, model, handlers)]
            const diagnostics = diagnosticsRow(ui, model)
            if (diagnostics) children.push(diagnostics)
            children.push(...statusLines(ui, view, model, handlers))
            if (model.missing) children.push(missingNode(ui, view, model, handlers))
            else if (model.glossary) children.push(glossaryNode(ui, view, model.glossary, handlers))
            else if (model.rules) children.push(rulesNode(ui, view, model.rules, handlers))
            else {
                children.push(
                    ui.row(
                        {
                            key: "fleet-lanes",
                            w: "full",
                            minW: 0,
                            shrink: false,
                            gap: SPACE.sm,
                            align: "center",
                            wrap: false,
                            clip: true,
                            scrollX: true,
                        },
                        [
                            ...model.columns.map((column) =>
                                txt(
                                    ui,
                                    `fleet-lane-${column.id}`,
                                    `${column.title} · ${column.countText}`,
                                    TYPE.meta,
                                    "text-base",
                                    { weight: 600, wrap: false, shrink: false },
                                ),
                            ),
                            txt(ui, "fleet-lane-archived", "Archived", TYPE.meta, "text-weak", {
                                weight: 600,
                                wrap: false,
                                shrink: false,
                            }),
                        ],
                    ),
                )
                children.push(sortControlsRow(ui, view, model, handlers))
                if (model.scrollCue) {
                    children.push(
                        txt(ui, "fleet-scroll-cue", "Scroll sideways for more columns", TYPE.meta, "text-weak"),
                    )
                }
                children.push(columnsNode(ui, view, model, handlers))
                const footer = [
                    txt(ui, "fleet-footer-sync", model.syncLabel, TYPE.meta, "text-weak"),
                    ...(model.versionLabel
                        ? [txt(ui, "fleet-footer-version", model.versionLabel, TYPE.meta, "text-weak")]
                        : []),
                ]
                children.push(
                    ui.row(
                        {
                            key: "fleet-footer",
                            w: "full",
                            minW: 0,
                            shrink: true,
                            gap: SPACE.sm,
                            align: "center",
                            wrap: true,
                        },
                        footer,
                    ),
                )
            }
            const pad = model.compact ? 12 : 16
            return dialogBody(ui, { key: "fleet-panel", pad, gap: SPACE.sm }, children)
        })
    }

    function renderTaskDetail(ui, view, model, handlers) {
        if (!model.detail) return null
        ui = uiFor(ui, Boolean(model.touchTargets))
        return view.Memo("fleet-task-detail", model.version, () => detailNode(ui, view, model.detail, handlers))
    }

    // Long plain text (repository context, rules, sync plan, postmortems) shown in
    // a plugin-owned page because host alerts cannot scroll their body. The title
    // and Close action stay pinned above the one scrolling body.
    function renderTextDialog(ui, view, data, handlers) {
        ui = uiFor(ui, Boolean(data.touchTargets))
        const title = typeof data.title === "string" ? data.title : ""
        const lines = (typeof data.body === "string" ? data.body : "").split("\n")
        const pinned = [
            ui.row({ key: "fleet-text-header", w: "full", minW: 0, gap: SPACE.sm, align: "center" }, [
                txt(ui, "fleet-text-title", title, TYPE.detailTitle, "text-base", { weight: 600, grow: 1 }),
                btn(ui, view, "fleet-text-close", "Close", "neutral", false, false, handlers.close),
            ]),
        ]
        const children = lines.map((line, index) =>
            blockTxt(ui, `fleet-text-line-${index}`, line === "" ? " " : line, TYPE.body, "text-base"),
        )
        return dialogBody(ui, { key: "fleet-text", gap: SPACE.sm, pad: SPACE.lg }, children, pinned)
    }

    return { renderBoard, renderTaskDetail, renderTextDialog }
}

module.exports = { createView }
