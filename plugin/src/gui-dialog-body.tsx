import type { JSX } from "solid-js"

/**
 * Shared body for every plugin-owned dialog page.
 *
 * Host dialogs expose no scroll option and large dialogs are a fixed-height
 * frame, so the body must be the single vertical scroller: it fills the frame,
 * bounds its height to the viewport, and scrolls its own overflow while the
 * dialog title and footer stay outside it. It is focusable so the keyboard
 * (arrows, PageUp/PageDown) scrolls it without a pointer.
 */
export function DialogBody(props: { children: JSX.Element }) {
    return (
        <div
            data-key="fleet-dialog-body"
            tabIndex={0}
            style={{
                display: "flex",
                "flex-direction": "column",
                "min-height": "0",
                "max-height": "min(64vh, 540px)",
                height: "min(64vh, 540px)",
                "overflow-y": "auto",
                "overflow-x": "hidden",
                "overscroll-behavior": "contain",
            }}
        >
            {props.children}
        </div>
    )
}
