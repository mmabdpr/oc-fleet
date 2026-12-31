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
    const RADIUS = tokens.radius
    const TARGETS = tokens.targets

    function uiFor(ui, touchTargets) {
        const minH = touchTargets ? TARGETS.touch : TARGETS.desktop
        const minW = touchTargets ? TARGETS.touch : TARGETS.desktop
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
                shrink: false,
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

    function headerRow(ui, view, model, handlers) {
        const control = (key, label, variant, disabled, loading, onPress) =>
            btn(ui, view, key, label, variant, disabled, loading, onPress, { shrink: false })
        const children = [
            txt(ui, "fleet-title", "Fleet board", TYPE.header, "text-base", { weight: 600 }),
            control(
                "fleet-loop",
                model.loopChipLabel,
                "ghost",
                model.restarting || model.busy,
                model.restarting || model.busy,
                handlers.loopMenu,
            ),
        ]
        if (model.loadLabel) {
            children.push(control("fleet-load", model.loadLabel, "ghost", false, false, handlers.showLoad))
        }
        children.push(
            control("fleet-refresh", model.refreshLabel, "ghost", false, model.refreshing, handlers.refresh),
            control("fleet-switch-view", model.viewButtonLabel, "ghost", model.viewForced, false, handlers.switchView),
            control("fleet-fleet-actions", model.actionsLabel, "ghost", false, false, handlers.fleetActions),
            control("fleet-add", model.addLabel, "neutral", !model.canAct, false, handlers.add),
        )
        return ui.row(
            { key: "fleet-header", w: "full", minW: 0, shrink: true, gap: SPACE.sm, align: "center", wrap: true },
            children,
        )
    }

    function noticeBar(ui, view, model, handlers) {
        const bar = model.noticeBar
        if (!bar) return null
        const paused = bar.actionKey === "fleet-pause"
        const onPress = paused ? handlers.resume : handlers.tick
        return ui.row(
            {
                key: "fleet-notice",
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.sm,
                pad: SPACE.md,
                border: "border-weak",
                radius: RADIUS.card,
                align: "center",
                wrap: true,
            },
            [
                txt(ui, "fleet-notice-title", bar.title, TYPE.body, paused ? "status-warn" : "text-base", {
                    weight: 600,
                }),
                txt(ui, "fleet-notice-text", bar.text, TYPE.meta, "text-weak", { grow: 1 }),
                btn(
                    ui,
                    view,
                    bar.actionKey,
                    bar.actionLabel,
                    paused ? "neutral" : "contrast",
                    bar.disabled,
                    paused ? false : model.busy,
                    onPress,
                ),
            ],
        )
    }

    function lanesRow(ui, view, model, handlers) {
        return ui.row(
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
                ...model.lanes.map((lane) =>
                    btn(ui, view, lane.key, lane.label, "ghost", false, false, () => handlers.setLane(lane.id), {
                        shrink: false,
                        pressed: lane.pressed,
                    }),
                ),
                ui.row(
                    {
                        key: "fleet-lane-archived",
                        minW: 0,
                        shrink: false,
                        minH: model.touchTargets ? TARGETS.touch : TARGETS.desktop,
                        align: "center",
                    },
                    [
                        txt(ui, "fleet-lane-archived-label", model.archivedLane.label, TYPE.meta, "text-weak", {
                            weight: 600,
                            wrap: false,
                            shrink: false,
                        }),
                    ],
                ),
            ],
        )
    }

    function toolbarRow(ui, view, model, handlers) {
        return ui.row(
            { key: "fleet-toolbar", w: "full", minW: 0, shrink: true, gap: SPACE.sm, align: "center", wrap: true },
            [
                btn(ui, view, "fleet-search", "Search", "ghost", false, false, handlers.search),
                btn(ui, view, "fleet-filter", model.filterButtonLabel, "ghost", false, false, handlers.filterMenu, {
                    pressed: model.filterActive,
                }),
                btn(ui, view, "fleet-sort", model.sortLabel, "ghost", false, false, handlers.sortMenu),
                btn(ui, view, "fleet-view-list", "List", "ghost", false, false, () => handlers.setView("list"), {
                    pressed: model.displayView === "list",
                }),
                btn(ui, view, "fleet-view-board", "Board", "ghost", false, false, () => handlers.setView("board"), {
                    pressed: model.displayView === "board",
                }),
            ],
        )
    }

    function filterStatusRow(ui, view, model, handlers) {
        if (!model.filterActive || model.noMatch) return null
        return ui.row(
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
                txt(ui, "fleet-filter-query", model.filterDetail, TYPE.meta, "text-base", { weight: 600, grow: 1 }),
                txt(ui, "fleet-filter-count", model.filterCountText, TYPE.meta, "text-weak"),
                btn(ui, view, "fleet-clear-filter", "Clear filters", "ghost", false, false, handlers.clearFilter),
            ],
        )
    }

    function stateCard(ui, key, children) {
        return ui.col(
            {
                key,
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.xs,
                pad: SPACE.lg,
                border: "border-weak",
                radius: RADIUS.card,
                align: "center",
            },
            children,
        )
    }

    function loadingCard(ui, model) {
        return stateCard(ui, "fleet-loading", [
            blockTxt(ui, "fleet-loading-title", "Loading", TYPE.columnTitle, "text-base", {
                textAlign: "center",
                weight: 600,
            }),
            blockTxt(ui, "fleet-loading-text", model.loadingText, TYPE.body, "text-weak", { textAlign: "center" }),
        ])
    }

    function errorCard(ui, view, model, handlers) {
        return stateCard(ui, "fleet-error", [
            blockTxt(ui, "fleet-error-title", "Error", TYPE.columnTitle, "status-danger", {
                textAlign: "center",
                weight: 600,
            }),
            blockTxt(ui, "fleet-error-text", model.error, TYPE.body, "status-danger", { textAlign: "center" }),
            btn(ui, view, "fleet-retry", "Retry", "ghost", false, false, handlers.refresh),
        ])
    }

    function errorBanner(ui, view, model, handlers) {
        return ui.row(
            {
                key: "fleet-error-banner",
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.sm,
                pad: SPACE.md,
                border: "border-weak",
                radius: RADIUS.card,
                align: "center",
                wrap: true,
            },
            [
                txt(ui, "fleet-error-text", model.error, TYPE.meta, "status-danger", { grow: 1 }),
                btn(ui, view, "fleet-retry", "Retry", "ghost", false, false, handlers.refresh),
            ],
        )
    }

    function sortWarningBanner(ui, model) {
        return ui.row(
            {
                key: "fleet-sort-warning",
                w: "full",
                minW: 0,
                shrink: true,
                pad: SPACE.md,
                border: "border-weak",
                radius: RADIUS.card,
                align: "center",
            },
            [txt(ui, "fleet-sort-warning-text", model.sortWarning, TYPE.meta, "status-warn", { grow: 1 })],
        )
    }

    function emptyCard(ui, view, model, handlers) {
        return stateCard(ui, "fleet-empty-state", [
            blockTxt(ui, "fleet-empty-title", "Empty", TYPE.columnTitle, "text-base", {
                textAlign: "center",
                weight: 600,
            }),
            blockTxt(ui, "fleet-empty-text", "No tasks yet. Add a task to start the board.", TYPE.body, "text-weak", {
                textAlign: "center",
            }),
            btn(ui, view, "fleet-empty-add", "Add task", "neutral", !model.canAct, false, handlers.add),
        ])
    }

    function noMatchCard(ui, view, model, handlers) {
        return stateCard(ui, "fleet-no-match", [
            blockTxt(ui, "fleet-no-match-title", "No matches", TYPE.columnTitle, "text-base", {
                textAlign: "center",
                weight: 600,
            }),
            blockTxt(
                ui,
                "fleet-no-match-text",
                "No tasks match. Adjust the filter or search to see more tasks.",
                TYPE.body,
                "text-weak",
                { textAlign: "center" },
            ),
            btn(ui, view, "fleet-clear-filter", "Clear filters", "ghost", false, false, handlers.clearFilter),
        ])
    }

    function stageRail(ui, item) {
        return ui.row(
            { key: `fleet-card-rail-${item.id}`, minW: 0, shrink: true, gap: 0, align: "center" },
            item.rail.map((stage) =>
                txt(ui, `fleet-card-rail-${item.id}-${stage.id}`, stage.glyph, TYPE.meta, stage.color, { wrap: false }),
            ),
        )
    }

    function cardMetaRow(ui, item) {
        const children = [
            txt(ui, `fleet-card-id-${item.id}`, item.id, TYPE.meta, "text-weak", { weight: 600 }),
            stageRail(ui, item),
        ]
        if (item.changeRequest) {
            children.push(txt(ui, `fleet-card-change-request-${item.id}`, item.changeRequest, TYPE.meta, "text-weak"))
        }
        children.push(txt(ui, `fleet-card-status-${item.id}`, item.statusText, TYPE.meta, item.statusColor))
        if (item.deps) children.push(txt(ui, `fleet-card-deps-${item.id}`, item.deps, TYPE.meta, "text-weak"))
        const risk = badge(ui, "risk", item.id, item.risk, item.riskTone)
        if (risk) children.push(risk)
        if (item.tagLine) {
            children.push(txt(ui, `fleet-card-tags-${item.id}`, item.tagLine, TYPE.meta, "text-weak", { wrap: false }))
        }
        return ui.row(
            {
                key: `fleet-card-meta-${item.id}`,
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

    function columnHeaderControls(ui, view, column, handlers, model) {
        const controls = []
        if (model.showTagControls) {
            controls.push(
                btn(ui, view, `fleet-tag-${column.id}`, column.tagLabel, "ghost", false, false, () =>
                    handlers.chooseColumnTags(column.id),
                ),
            )
        }
        controls.push(
            btn(ui, view, `fleet-sort-${column.id}`, column.sortLabel, "ghost", false, false, () =>
                handlers.chooseSort(column.id),
            ),
        )
        if (column.hasSort && column.direction) {
            controls.push(
                btn(ui, view, `fleet-sort-flip-${column.id}`, column.direction, "ghost", false, false, () =>
                    handlers.flipSort(column.id),
                ),
            )
        }
        return controls
    }

    function cardNode(ui, view, item, handlers, model) {
        const top = [
            txt(ui, `fleet-card-glyph-${item.id}`, item.glyph, TYPE.meta, item.statusColor, {
                wrap: false,
                shrink: false,
            }),
            txt(ui, `fleet-card-title-${item.id}`, item.title, TYPE.cardTitle, "text-base", {
                weight: 600,
                grow: 1,
                minW: 0,
            }),
        ]
        if (!model.compact) {
            const size = badge(ui, "size", item.id, item.size, "text-weak")
            if (size) top.push(size)
        }
        const priority = badge(ui, "priority", item.id, item.priority, "text-base")
        if (priority) top.push(priority)
        const children = [
            ui.row(
                {
                    key: `fleet-card-top-${item.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: SPACE.sm,
                    align: "center",
                    wrap: false,
                },
                top,
            ),
            cardMetaRow(ui, item),
        ]
        if (item.flags) {
            children.push(blockTxt(ui, `fleet-card-flags-${item.id}`, item.flags, TYPE.meta, "text-weak"))
        }
        if (item.blocked) {
            children.push(blockTxt(ui, `fleet-card-reason-${item.id}`, item.blocked, TYPE.meta, "status-danger"))
        }
        return ui.col(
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
            children,
        )
    }

    function groupNode(ui, view, column, handlers, model) {
        const closed = column.collapsed
        const header = btn(
            ui,
            view,
            `fleet-group-toggle-${column.id}`,
            `${closed ? "▸" : "▾"} ${column.title} ${column.countText}`,
            "ghost",
            false,
            false,
            () => handlers.toggleGroup(column.id),
            { shrink: false },
        )
        const children = [
            ui.row(
                {
                    key: `fleet-column-header-${column.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: SPACE.xs,
                    align: "center",
                    wrap: false,
                },
                [header, ...columnHeaderControls(ui, view, column, handlers, model)],
            ),
        ]
        if (!closed) {
            const cards = column.items.map((item) => cardNode(ui, view, item, handlers, model))
            if (cards.length === 0) {
                cards.push(blockTxt(ui, `fleet-empty-${column.id}`, column.emptyText, TYPE.body, "text-weak"))
            }
            children.push(
                ui.col(
                    { key: `fleet-column-cards-${column.id}`, w: "full", minW: 0, shrink: true, gap: SPACE.xs },
                    cards,
                ),
            )
        }
        return ui.col({ key: `fleet-column-${column.id}`, w: "full", minW: 0, shrink: true, gap: SPACE.xs }, children)
    }

    function listNode(ui, view, model, handlers) {
        return ui.col(
            { key: "fleet-list", w: "full", minW: 0, shrink: true, gap: SPACE.md },
            model.listColumns.map((column) => groupNode(ui, view, column, handlers, model)),
        )
    }

    function columnNode(ui, view, column, handlers, model, layout) {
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
            [
                txt(ui, `fleet-column-title-${column.id}`, column.title, TYPE.columnTitle, "text-base", {
                    weight: 600,
                    grow: 1,
                }),
                ...columnHeaderControls(ui, view, column, handlers, model),
                txt(ui, `fleet-column-count-${column.id}`, column.countText, TYPE.meta, "text-base", {
                    wrap: false,
                }),
            ],
        )
        const cards = column.items.map((item) => cardNode(ui, view, item, handlers, model))
        if (cards.length === 0) {
            cards.push(blockTxt(ui, `fleet-empty-${column.id}`, column.emptyText, TYPE.body, "text-weak"))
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
            cards,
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
            model.boardColumns.map((column) => columnNode(ui, view, column, handlers, model, layout)),
        )
    }

    function footerNode(ui, model) {
        if (!model.footerVersion) return null
        return ui.row(
            { key: "fleet-footer", w: "full", minW: 0, shrink: true, gap: SPACE.sm, align: "center", wrap: true },
            [txt(ui, "fleet-footer-version", model.footerVersion, TYPE.meta, "text-weak")],
        )
    }

    function missingNode(ui, view, model, handlers) {
        return ui.col(
            {
                key: "fleet-missing",
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.sm,
                pad: SPACE.lg,
                border: "border-weak",
                radius: RADIUS.card,
                align: "center",
            },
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

    // An empty text node has no height, so a blank line keeps one space.
    function lineTxt(ui, key, line, extra) {
        return blockTxt(ui, key, line === "" ? " " : line, TYPE.body, "text-base", extra)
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

    function propertyCell(ui, view, detail, row, handlers) {
        return ui.col(
            {
                key: `fleet-detail-meta-${row.index}`,
                w: 0,
                minW: 0,
                grow: 1,
                shrink: true,
                gap: SPACE.xs,
            },
            [
                txt(ui, `fleet-detail-meta-label-${row.index}`, row.label, TYPE.meta, "text-weak"),
                metaValue(ui, view, detail, row, handlers),
            ],
        )
    }

    function propertyGrid(ui, view, detail, handlers) {
        const rows = []
        for (let at = 0; at < detail.meta.length; at += 2) {
            const cells = detail.meta.slice(at, at + 2).map((row) => propertyCell(ui, view, detail, row, handlers))
            if (cells.length === 1) {
                cells.push(
                    ui.col(
                        {
                            key: `fleet-detail-meta-spacer-${at / 2}`,
                            w: 0,
                            minW: 0,
                            grow: 1,
                            shrink: true,
                        },
                        [],
                    ),
                )
            }
            rows.push(
                ui.row(
                    {
                        key: `fleet-detail-meta-row-${at / 2}`,
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.sm,
                        align: "start",
                        wrap: false,
                    },
                    cells,
                ),
            )
        }
        return ui.col(
            {
                key: "fleet-detail-properties",
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.sm,
            },
            rows,
        )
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

    function stageCards(ui, stages) {
        return ui.row(
            { key: "fleet-detail-stages", w: "full", minW: 0, shrink: true, gap: SPACE.sm, wrap: true, align: "start" },
            stages.map((stage) =>
                ui.col(
                    {
                        key: `fleet-detail-stage-card-${stage.id}`,
                        minW: 120,
                        grow: 1,
                        shrink: true,
                        gap: SPACE.xs,
                        pad: SPACE.sm,
                        border: "border-weak",
                        radius: RADIUS.card,
                    },
                    [
                        ui.row(
                            {
                                key: `fleet-detail-stage-head-${stage.id}`,
                                minW: 0,
                                shrink: true,
                                gap: SPACE.xs,
                                align: "center",
                            },
                            [
                                txt(ui, `fleet-detail-stage-marker-${stage.id}`, "●", TYPE.meta, stage.color, {
                                    wrap: false,
                                }),
                                txt(ui, `fleet-detail-stage-${stage.id}`, stage.label, TYPE.meta, "text-weak", {
                                    weight: 600,
                                }),
                            ],
                        ),
                        txt(ui, `fleet-detail-stage-value-${stage.id}`, stage.value, TYPE.meta, "text-base"),
                    ],
                ),
            ),
        )
    }

    function nextActionCard(ui, view, detail, handlers) {
        const next = detail.nextAction
        return ui.col(
            {
                key: "fleet-detail-next-card",
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.xs,
                pad: SPACE.md,
                border: "border-weak",
                radius: RADIUS.card,
            },
            [
                txt(ui, "fleet-detail-next-title", next.title, TYPE.body, "text-base", { weight: 600 }),
                txt(ui, "fleet-detail-next-text", next.detail, TYPE.meta, "text-weak", { grow: 1 }),
                btn(ui, view, "fleet-detail-next-action", next.actionLabel, "contrast", false, false, () =>
                    handlers.taskActions(detail.id),
                ),
            ],
        )
    }

    function tabsRow(ui, view, detail, handlers, touchTargets) {
        const target = touchTargets ? TARGETS.touch : TARGETS.desktop
        return ui.row(
            { key: "fleet-detail-tabs", w: "full", minW: 0, shrink: true, gap: SPACE.sm, align: "center", wrap: true },
            detail.tabs.map((tab) =>
                ui.col(
                    {
                        key: `fleet-detail-tab-${tab.id}`,
                        minW: target,
                        minH: target,
                        shrink: true,
                        focusable: true,
                        pad: SPACE.xs,
                        radius: RADIUS.control,
                        align: "center",
                        onPress: view.Handler(() => handlers.setDetailTab(tab.id)),
                        ...(tab.active ? { border: "border-weak" } : {}),
                    },
                    [
                        txt(
                            ui,
                            `fleet-detail-tab-label-${tab.id}`,
                            tab.label,
                            TYPE.body,
                            tab.active ? "text-base" : "text-weak",
                            {
                                weight: tab.active ? 600 : 400,
                            },
                        ),
                    ],
                ),
            ),
        )
    }

    function attachmentsBlock(ui, view, detail, handlers) {
        const children = [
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
            children.push(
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
        return ui.col(
            {
                key: "fleet-detail-attachments-block",
                w: "full",
                minW: 0,
                shrink: true,
                gap: SPACE.xs,
                radius: RADIUS.control,
            },
            children,
        )
    }

    function detailNode(ui, view, detail, handlers, touchTargets) {
        const action = (key, label, disabled, loading, onPress) =>
            btn(ui, view, key, label, "ghost", disabled, loading, onPress, { shrink: false })
        const top = [
            action("fleet-detail-back", "Back", !detail.canBack, false, handlers.backDetail),
            action("fleet-detail-prev", "Prev", !detail.canPrev, false, () => handlers.stepDetail("prev")),
            action("fleet-detail-next", "Next", !detail.canNext, false, () => handlers.stepDetail("next")),
        ]
        if (detail.changeRequest) {
            top.push(
                txt(ui, "fleet-detail-change-request", detail.changeRequest, TYPE.meta, "text-base", { weight: 600 }),
            )
        }
        top.push(
            action("fleet-detail-refresh", "Refresh", false, detail.loading, handlers.refreshDetail),
            action("fleet-detail-actions", "Actions", false, false, () => handlers.taskActions(detail.id)),
            action("fleet-detail-close", "Close", false, false, handlers.closeDetail),
        )
        const pinned = [
            ui.row({ key: "fleet-detail-header", w: "full", minW: 0, gap: SPACE.sm, align: "center", wrap: true }, top),
        ]
        const children = [
            blockTxt(ui, "fleet-detail-title", detail.title, TYPE.detailTitle, "text-base", { weight: 600 }),
        ]
        if (detail.statusLabel) {
            children.push(
                ui.row(
                    {
                        key: "fleet-detail-facts",
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: SPACE.xs,
                        align: "center",
                        wrap: true,
                    },
                    [
                        txt(ui, "fleet-detail-glyph", detail.glyph, TYPE.meta, detail.statusColor, { wrap: false }),
                        txt(ui, "fleet-detail-status", detail.statusLabel, TYPE.meta, detail.statusColor),
                        txt(ui, "fleet-detail-id", detail.id, TYPE.meta, "text-weak", { weight: 600 }),
                    ],
                ),
            )
        }
        if (detail.loading) {
            children.push(blockTxt(ui, "fleet-detail-loading", "Loading task…", TYPE.body, "text-weak"))
        }
        if (detail.error) children.push(blockTxt(ui, "fleet-detail-error", detail.error, TYPE.body, "status-danger"))
        if (detail.stages.length > 0) children.push(stageCards(ui, detail.stages))
        if (detail.nextAction) children.push(nextActionCard(ui, view, detail, handlers))
        children.push(tabsRow(ui, view, detail, handlers, touchTargets))
        const sections = new Map(detail.sections.map((section) => [section.key, section]))
        const addSections = (keys) => {
            for (const key of keys) {
                const section = sections.get(key)
                if (section) children.push(...sectionNodes(ui, view, section, handlers))
            }
        }
        if (detail.activeTab === "overview") {
            addSections(["description", "blocked"])
            if (detail.meta.length > 0) {
                children.push(headingTxt(ui, "fleet-detail-properties-heading", "Properties"))
                children.push(propertyGrid(ui, view, detail, handlers))
            }
            addSections(["dependencies", "children", "acceptance"])
        } else if (detail.activeTab === "reviews") {
            addSections(["reviews", "verification"])
            if (!sections.has("reviews") && !sections.has("verification")) {
                children.push(
                    blockTxt(ui, "fleet-detail-reviews-empty", "No reviews recorded.", TYPE.body, "text-weak"),
                )
            }
        } else if (detail.activeTab === "activity") {
            addSections(["checkpoint", "events"])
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
        } else {
            addSections(["delivery", "sync", "files"])
            children.push(attachmentsBlock(ui, view, detail, handlers))
        }
        return dialogBody(ui, { key: "fleet-detail", gap: SPACE.lg, pad: SPACE.lg }, children, pinned)
    }

    function renderBoard(ui, view, model, handlers) {
        ui = uiFor(ui, Boolean(model.touchTargets))
        return view.Memo("fleet-panel", model.version, () => {
            const children = [headerRow(ui, view, model, handlers)]
            const notice = noticeBar(ui, view, model, handlers)
            if (notice) children.push(notice)
            if (model.notice) {
                children.push(blockTxt(ui, "fleet-notice-message", model.notice, TYPE.meta, "text-weak"))
            }
            if (model.missing) {
                children.push(missingNode(ui, view, model, handlers))
            } else if (model.glossary) {
                children.push(glossaryNode(ui, view, model.glossary, handlers))
            } else if (model.rules) {
                children.push(rulesNode(ui, view, model.rules, handlers))
            } else {
                children.push(lanesRow(ui, view, model, handlers))
                children.push(toolbarRow(ui, view, model, handlers))
                const filterStatus = filterStatusRow(ui, view, model, handlers)
                if (filterStatus) children.push(filterStatus)
                if (model.error && model.loaded) children.push(errorBanner(ui, view, model, handlers))
                if (model.sortWarning) children.push(sortWarningBanner(ui, model))
                if (model.loading) {
                    children.push(loadingCard(ui, model))
                } else if (model.error && !model.loaded) {
                    children.push(errorCard(ui, view, model, handlers))
                } else if (model.empty) {
                    children.push(emptyCard(ui, view, model, handlers))
                } else if (model.noMatch) {
                    children.push(noMatchCard(ui, view, model, handlers))
                } else if (model.displayView === "board") {
                    if (model.scrollCue) {
                        children.push(
                            txt(ui, "fleet-scroll-cue", "Scroll sideways for more columns", TYPE.meta, "text-weak"),
                        )
                    }
                    children.push(columnsNode(ui, view, model, handlers))
                } else {
                    children.push(listNode(ui, view, model, handlers))
                }
                const footer = footerNode(ui, model)
                if (footer) children.push(footer)
            }
            const pad = model.compact ? SPACE.md : SPACE.lg
            return dialogBody(ui, { key: "fleet-panel", pad, gap: SPACE.sm }, children)
        })
    }

    function renderTaskDetail(ui, view, model, handlers) {
        if (!model.detail) return null
        ui = uiFor(ui, Boolean(model.touchTargets))
        return view.Memo("fleet-task-detail", model.version, () =>
            detailNode(ui, view, model.detail, handlers, Boolean(model.touchTargets)),
        )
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
