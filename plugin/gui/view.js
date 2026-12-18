/* global module */

// Owned view adapter over the unowned @opencode/ui node constructors. View
// code renders only the projected board read model and forwards user events to
// controller handlers; it never reads storage or mutates board state.

const DEFAULT_LAYOUT = Object.freeze({ columnsPerRow: 2, columnWidth: "48%", gap: 8, width: 0 })

function layoutOf(model) {
    return model.layout || DEFAULT_LAYOUT
}

function txt(ui, key, content, size, color, extra) {
    return ui.text(content, { key, size, color, wrap: true, shrink: true, minW: 0, ...extra })
}

function blockTxt(ui, key, content, size, color, extra) {
    return txt(ui, key, content, size, color, { w: "full", ...extra })
}

function headingTxt(ui, key, content) {
    return blockTxt(ui, key, content, 12, "text-base", { weight: 600 })
}

function btn(ui, view, key, label, variant, disabled, loading, onPress) {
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
    })
}

function headerRow(ui, model) {
    const children = [
        txt(ui, "fleet-title", "Fleet board", 16, "text-base"),
        txt(ui, "fleet-directory", model.directory || "No workspace", 11, "text-weak"),
    ]
    if (model.counts) children.push(txt(ui, "fleet-counts", model.counts, 11, "text-weak"))
    if (model.versionLabel) children.push(txt(ui, "fleet-version", model.versionLabel, 11, "text-weak"))
    return ui.row(
        { key: "fleet-header", w: "full", minW: 0, shrink: true, gap: 8, align: "center", wrap: true },
        children,
    )
}

function actionRows(ui, view, model, handlers) {
    const disabled = !model.canAct
    const actions = [
        btn(ui, view, "fleet-refresh", "Refresh", "neutral", false, model.refreshing, handlers.refresh),
        btn(ui, view, "fleet-switch-view", model.viewLabel, "ghost", false, false, handlers.switchView),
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
        btn(ui, view, "fleet-add", "Add task", "neutral", disabled, false, handlers.add),
        btn(ui, view, "fleet-task-actions", "Task actions", "ghost", disabled, false, handlers.taskActions),
        btn(ui, view, "fleet-fleet-actions", "Fleet actions", "ghost", disabled, false, handlers.fleetActions),
        btn(ui, view, "fleet-rules", "Rules", "ghost", disabled, false, handlers.openRules),
        btn(ui, view, "fleet-search", "Filter tasks…", "ghost", disabled, false, handlers.search),
    ]
    actions.push(
        ui.button({
            key: "fleet-sync",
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
    )
    if (model.filterActive) {
        actions.push(btn(ui, view, "fleet-clear-filter", "Clear filter", "ghost", false, false, handlers.clearFilter))
    }
    if (model.hasLoop) {
        actions.push(btn(ui, view, "fleet-open-loop", "Open loop", "ghost", false, false, handlers.openLoop))
    }
    if (model.coordinator) {
        actions.push(
            btn(
                ui,
                view,
                "fleet-open-coordinator",
                model.coordinatorLabel,
                "ghost",
                false,
                false,
                handlers.openCoordinator,
            ),
        )
    }
    return ui.row({ key: "fleet-actions", w: "full", minW: 0, shrink: true, gap: 6, wrap: true }, actions)
}

function statusLines(ui, view, model, handlers) {
    const children = []
    if (model.load) children.push(blockTxt(ui, "fleet-load", model.load, 11, "text-weak"))
    if (model.tick) children.push(blockTxt(ui, "fleet-tick-line", model.tick, 11, "text-weak"))
    if (!model.missing && (model.refreshing || !model.loaded)) {
        children.push(
            ui.row({ key: "fleet-loading", w: "full", minW: 0, shrink: true, gap: 6, align: "center", wrap: true }, [
                txt(ui, "fleet-loading-text", model.loadingText, 11, "text-weak"),
            ]),
        )
    }
    if (model.error) {
        children.push(
            ui.row({ key: "fleet-error", w: "full", minW: 0, shrink: true, gap: 6, align: "center", wrap: true }, [
                txt(ui, "fleet-error-text", model.error, 11, "status-danger", { grow: 1 }),
                btn(ui, view, "fleet-retry", "Retry", "ghost", false, false, handlers.refresh),
            ]),
        )
    }
    if (model.notice) children.push(blockTxt(ui, "fleet-notice", model.notice, 11, "text-weak"))
    return children
}

function columnNode(ui, view, column, handlers, layout) {
    const headerChildren = [
        txt(ui, `fleet-column-title-${column.id}`, column.title, 13, "text-base"),
        btn(ui, view, `fleet-sort-${column.id}`, column.sortLabel, "ghost", false, false, () =>
            handlers.chooseSort(column.id),
        ),
    ]
    if (column.hasSort) {
        headerChildren.push(
            btn(ui, view, `fleet-sort-flip-${column.id}`, column.direction, "ghost", false, false, () =>
                handlers.flipSort(column.id),
            ),
        )
    }
    headerChildren.push(txt(ui, `fleet-column-count-${column.id}`, column.countText, 11, "text-weak"))
    const children = [
        ui.row(
            {
                key: `fleet-column-header-${column.id}`,
                w: "full",
                minW: 0,
                shrink: true,
                gap: 4,
                align: "center",
                wrap: true,
            },
            headerChildren,
        ),
    ]
    if (column.loading) {
        children.push(blockTxt(ui, `fleet-column-loading-${column.id}`, "loading…", 11, "text-weak"))
    }
    if (column.empty) {
        children.push(blockTxt(ui, `fleet-empty-${column.id}`, "No tasks", 11, "text-weak"))
    }
    for (const item of column.items) {
        const cardChildren = [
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
                    txt(ui, `fleet-card-id-${item.id}`, item.id, 11, "text-weak"),
                    txt(ui, `fleet-card-size-${item.id}`, item.size, 10, "text-weak"),
                    txt(ui, `fleet-card-risk-${item.id}`, item.risk, 10, item.riskColor),
                    txt(ui, `fleet-card-priority-${item.id}`, item.priority, 10, "text-weak"),
                ],
            ),
            blockTxt(ui, `fleet-card-title-${item.id}`, item.title, 12, "text-base"),
        ]
        if (item.flags) {
            cardChildren.push(blockTxt(ui, `fleet-card-flags-${item.id}`, item.flags, 10, "text-weak"))
        }
        if (item.blocked) {
            cardChildren.push(blockTxt(ui, `fleet-card-blocked-${item.id}`, item.blocked, 10, "status-danger"))
        }
        children.push(
            ui.col(
                {
                    key: `fleet-card-${item.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 2,
                    pad: 6,
                    border: "border-weak",
                    radius: 5,
                    onPress: view.Handler(() => handlers.openTask(item.id)),
                },
                cardChildren,
            ),
        )
    }
    return ui.col(
        {
            key: `fleet-column-${column.id}`,
            w: layout.columnWidth,
            minW: 0,
            shrink: true,
            clip: true,
            gap: 4,
            pad: 8,
            border: "border-weak",
            radius: 6,
        },
        children,
    )
}

function columnsNode(ui, view, model, handlers) {
    const layout = layoutOf(model)
    return ui.row(
        {
            key: "fleet-columns",
            w: "full",
            minW: 0,
            shrink: true,
            gap: layout.gap,
            align: "start",
            wrap: true,
        },
        model.columns.map((column) => columnNode(ui, view, column, handlers, layout)),
    )
}

function missingNode(ui, model) {
    return ui.col({ key: "fleet-missing", w: "full", minW: 0, shrink: true, gap: 6, pad: 24, align: "center" }, [
        blockTxt(ui, "fleet-missing-title", "No Fleet board in this workspace", 15, "text-base", {
            textAlign: "center",
        }),
        blockTxt(ui, "fleet-missing-workspace", `Workspace: ${model.directory}`, 12, "text-weak", {
            textAlign: "center",
        }),
        blockTxt(
            ui,
            "fleet-missing-detail",
            "Fleet is not initialized here. Run /fleet init to create a board.",
            12,
            "text-weak",
            { textAlign: "center" },
        ),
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
                gap: 6,
                align: "center",
                wrap: true,
            },
            [
                txt(ui, "fleet-rules-title", "Project rules", 13, "text-base"),
                btn(ui, view, "fleet-rules-refresh", "Refresh", "ghost", false, rules.loading, handlers.refreshRules),
                btn(ui, view, "fleet-rules-add", "Add rule", "neutral", false, false, handlers.addRule),
                btn(ui, view, "fleet-rules-review", "Review", "neutral", false, false, handlers.reviewRules),
                btn(ui, view, "fleet-rules-close", "Close", "ghost", false, false, handlers.closeRules),
            ],
        ),
    ]
    if (rules.loading) children.push(blockTxt(ui, "fleet-rules-loading", "Loading rules…", 11, "text-weak"))
    if (rules.error) children.push(blockTxt(ui, "fleet-rules-error", rules.error, 11, "status-danger"))
    if (rules.empty) children.push(blockTxt(ui, "fleet-rules-empty", "No project rules.", 11, "text-weak"))
    for (const rule of rules.rules) {
        const ruleHeader = [
            txt(ui, `fleet-rule-id-${rule.id}`, rule.id, 11, "text-weak"),
            txt(ui, `fleet-rule-title-${rule.id}`, rule.title, 12, "text-base"),
            txt(ui, `fleet-rule-meta-${rule.id}`, rule.meta, 10, "text-weak"),
        ]
        if (rule.enforcement) {
            ruleHeader.push(txt(ui, `fleet-rule-enforcement-${rule.id}`, rule.enforcement, 10, "text-weak"))
        }
        if (rule.archived) ruleHeader.push(txt(ui, `fleet-rule-archived-${rule.id}`, "archived", 10, "text-weak"))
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
                [txt(ui, `fleet-rule-scope-${rule.id}`, rule.scopeLabel, 10, "text-weak")],
            ),
        ]
        if (rule.check) {
            ruleChildren.push(blockTxt(ui, `fleet-rule-check-${rule.id}`, `check: ${rule.check}`, 10, "text-weak"))
        }
        if (rule.source) {
            ruleChildren.push(blockTxt(ui, `fleet-rule-source-${rule.id}`, `source: ${rule.source}`, 10, "text-weak"))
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
        if (rule.text) ruleChildren.push(blockTxt(ui, `fleet-rule-text-${rule.id}`, rule.text, 11, "text-weak"))
        children.push(
            ui.col(
                {
                    key: `fleet-rule-${rule.id}`,
                    w: "full",
                    minW: 0,
                    shrink: true,
                    gap: 2,
                    pad: 6,
                    border: "border-weak",
                    radius: 5,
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
            gap: 6,
            pad: 8,
            border: "border-weak",
            radius: 6,
        },
        children,
    )
}

function detailNode(ui, view, detail, handlers) {
    const children = [
        ui.row(
            {
                key: "fleet-detail-header",
                w: "full",
                minW: 0,
                shrink: true,
                gap: 6,
                align: "center",
                wrap: true,
            },
            [
                txt(ui, "fleet-detail-title", detail.title, 14, "text-base"),
                btn(ui, view, "fleet-detail-back", "Back", "ghost", !detail.canBack, false, handlers.backDetail),
                btn(
                    ui,
                    view,
                    "fleet-detail-refresh",
                    "Refresh",
                    "ghost",
                    false,
                    detail.loading,
                    handlers.refreshDetail,
                ),
                btn(ui, view, "fleet-detail-close", "Close", "ghost", false, false, handlers.closeDetail),
            ],
        ),
    ]
    if (detail.loading) children.push(blockTxt(ui, "fleet-detail-loading", "Loading task…", 11, "text-weak"))
    if (detail.error) children.push(blockTxt(ui, "fleet-detail-error", detail.error, 11, "status-danger"))
    if (detail.statusLine) children.push(blockTxt(ui, "fleet-detail-status", detail.statusLine, 11, "text-weak"))
    if (detail.reviewSummary) {
        children.push(blockTxt(ui, "fleet-detail-review-summary", detail.reviewSummary, 11, "text-weak"))
    }
    detail.meta.forEach((row, index) => {
        if (row.linkId) {
            children.push(
                ui.row(
                    {
                        key: `fleet-detail-meta-${index}`,
                        w: "full",
                        minW: 0,
                        shrink: true,
                        gap: 4,
                        align: "center",
                        wrap: true,
                    },
                    [
                        txt(ui, `fleet-detail-meta-label-${index}`, `${row.label}:`, 11, "text-weak"),
                        btn(ui, view, `fleet-detail-meta-link-${index}`, row.value, "ghost", false, false, () =>
                            handlers.openLinkedTask(row.linkId),
                        ),
                    ],
                ),
            )
        } else {
            children.push(blockTxt(ui, `fleet-detail-meta-${index}`, `${row.label}: ${row.value}`, 11, "text-weak"))
        }
    })
    for (const section of detail.sections) {
        if (section.key === "attachments") continue
        children.push(headingTxt(ui, `fleet-detail-section-${section.key}`, section.title))
        if (section.links && section.links.length > 0) {
            section.links.forEach((link, index) => {
                children.push(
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
            })
        } else {
            section.lines.forEach((line, index) => {
                children.push(blockTxt(ui, `fleet-detail-line-${section.key}-${index}`, line, 11, "text-base"))
            })
        }
    }
    const attachments = detail.attachments
    children.push(
        ui.row(
            {
                key: "fleet-attachments-header",
                w: "full",
                minW: 0,
                shrink: true,
                gap: 6,
                align: "center",
                wrap: true,
            },
            [
                headingTxt(ui, "fleet-detail-section-attachments", "Attachments"),
                btn(ui, view, "fleet-attachment-add", "Add attachment", "ghost", false, false, handlers.addAttachment),
            ],
        ),
    )
    for (const attachment of attachments) {
        children.push(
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
                    txt(ui, `fleet-attachment-name-${attachment.id}`, attachment.displayName, 11, "text-base"),
                    txt(
                        ui,
                        `fleet-attachment-meta-${attachment.id}`,
                        `${attachment.mediaType} · ${attachment.sizeLabel}`,
                        10,
                        "text-weak",
                    ),
                    txt(ui, `fleet-attachment-path-${attachment.id}`, attachment.storagePath, 10, "text-weak"),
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
    return ui.col(
        {
            key: "fleet-detail",
            w: "full",
            minW: 0,
            shrink: true,
            gap: 4,
            pad: 8,
            border: "border-weak",
            radius: 6,
        },
        children,
    )
}

function renderBoard(ui, view, model, handlers) {
    return view.Memo("fleet-panel", model.version, () => {
        const children = [
            headerRow(ui, model),
            actionRows(ui, view, model, handlers),
            ...statusLines(ui, view, model, handlers),
        ]
        if (model.missing) children.push(missingNode(ui, model))
        else children.push(columnsNode(ui, view, model, handlers))
        if (model.rules) children.push(rulesNode(ui, view, model.rules, handlers))
        if (model.detail) children.push(detailNode(ui, view, model.detail, handlers))
        const pad = model.compact ? 8 : 12
        return ui.col(
            {
                key: "fleet-panel",
                w: "full",
                h: "full",
                minW: 0,
                shrink: true,
                clip: true,
                pad,
                gap: 8,
                scrollY: true,
            },
            children,
        )
    })
}

module.exports = { renderBoard }
