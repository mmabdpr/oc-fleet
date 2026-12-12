import type { ShellContext } from "./gui-shell"
import type { ActionPorts } from "./gui-controller"
import { attachmentPath } from "./ui-model.ts"
import type { AttachmentMetadata } from "./ui-model.ts"
import type { SelectOption } from "./ui-actions.ts"
import { attachmentFailure, readPickedFileFromInput, type AttachmentPick } from "./ui-actions.ts"

/** Adapt the shell's dialogs and toast to the attachment command ports. */
export function guiAttachmentPorts(
    host: Pick<ShellContext, "t" | "dialogs" | "toast">,
    root: string,
    call: (method: string, params?: Record<string, unknown>) => Promise<{ result: unknown }>,
): ActionPorts {
    return {
        root,
        call,
        alert: async (title, message) => await host.dialogs.alert({ title, description: message }),
        confirm: async (title, message) => await host.dialogs.confirm({ title, description: message }),
        prompt: async (title, options) =>
            await host.dialogs.prompt({
                title,
                description: options?.description,
                placeholder: options?.placeholder,
                value: options?.value,
            }),
        select: async <T>(title: string, options: readonly SelectOption<T>[], current?: T) =>
            await host.dialogs.select({ title, options, current }),
        toast: (text, variant) =>
            host.toast.show({
                title: host.t("title"),
                description: text,
                variant,
            }),
    }
}

/** Reveal a stored attachment in the shell's file manager, or show its path when unavailable. */
export function guiAttachmentReveal(
    host: Pick<ShellContext, "desktop" | "toast">,
    root: string,
): (attachment: AttachmentMetadata) => Promise<void> {
    return async (attachment) => {
        const path = attachmentPath(root, attachment.storage_path)
        if (host.desktop) {
            await host.desktop.reveal(path)
            return
        }
        host.toast.show({
            title: attachment.display_name,
            description: path,
        })
    }
}

/** The browser file input boundary used by the GUI picker. */
export function createBrowserFileInput(): HTMLInputElement {
    return document.createElement("input")
}

/**
 * Register a cancellation signal for hosts without the file input cancel event.
 * There is deliberately no `hostSupportsCancel` capability export: a global
 * `oncancel` probe does not prove the file input fires `cancel`, so the fallback
 * is registered on every host and a real `cancel` event settles first.
 */
export type PickerFallback = (cancel: () => void) => () => void

/**
 * Default fallback: treat a window focus after the dialog as a cancelled pick.
 * The cancel signal is deferred one task because some hosts fire `focus` before
 * the `change` event installs the selected `FileList`; the picker re-checks its
 * state and the input before accepting the cancel.
 */
export function cancelOnWindowFocus(cancel: () => void): () => void {
    let stopped = false
    const listener = () => {
        setTimeout(() => {
            if (stopped) return
            cancel()
        }, 0)
    }
    window.addEventListener("focus", listener)
    return () => {
        stopped = true
        window.removeEventListener("focus", listener)
    }
}

/** Build a GUI picker over the browser file input boundary. */
export function createBrowserAttachmentPicker(
    createInput: () => HTMLInputElement,
    fallback: PickerFallback = cancelOnWindowFocus,
): () => Promise<AttachmentPick | undefined> {
    return () =>
        new Promise((resolve, reject) => {
            const input = createInput()
            input.type = "file"
            input.style.display = "none"
            let settled = false
            let reading = false
            let stopFallback: (() => void) | undefined
            const settle = (done: () => void) => {
                if (settled) return
                settled = true
                stopFallback?.()
                input.remove()
                done()
            }
            input.addEventListener("change", () => {
                reading = true
                readPickedFileFromInput(input).then(
                    (pick) => settle(() => resolve(pick)),
                    (error: unknown) => settle(() => reject(error)),
                )
            })
            input.addEventListener("cancel", () => settle(() => resolve(undefined)))
            document.body.append(input)
            // Some hosts expose an oncancel handler without firing input cancel, so register the
            // focus fallback everywhere; settle stays idempotent and selection/reading wins.
            stopFallback = fallback(() => {
                // A deferred focus can race the change event; a selection, an in-flight read,
                // or a late cancel after settle must never drop a picked file.
                if (settled || reading || input.files?.length) return
                settle(() => resolve(undefined))
            })
            if (settled) {
                stopFallback()
                stopFallback = undefined
            } else {
                try {
                    input.click()
                } catch (error) {
                    settle(() => reject(error))
                }
            }
        })
}

/** Compose a picker with the add command for a one-click GUI action. */
export function createBrowserAddAttachment(
    pick: () => Promise<AttachmentPick | undefined>,
    add: (pick: AttachmentPick) => Promise<void>,
    fail?: (error: unknown) => void,
): () => Promise<void> {
    return async () => {
        try {
            const picked = await pick()
            if (picked) await add(picked)
        } catch (error) {
            fail?.(error)
        }
    }
}

/** Report a GUI attachment failure through the shell toast. */
export function guiAttachmentFailure(host: Pick<ShellContext, "t" | "toast">): (error: unknown) => void {
    return (error) => {
        host.toast.show({
            title: host.t("title"),
            description: attachmentFailure("add", error),
            variant: "error",
        })
    }
}
