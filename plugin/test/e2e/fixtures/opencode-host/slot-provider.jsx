import { createComponent, createContext, useContext } from "solid-js"

/**
 * @typedef {object} PluginSlotProviderProps
 * @property {unknown} value
 * @property {import("solid-js").JSX.Element} [children]
 */

/** @type {import("solid-js").Context<unknown>} */
const PluginContext = createContext()

/**
 * @param {PluginSlotProviderProps} props
 */
export function PluginSlotProvider(props) {
    return createComponent(PluginContext.Provider, {
        get value() {
            return props.value
        },
        get children() {
            return props.children
        },
    })
}

export function usePlugin() {
    const value = useContext(PluginContext)
    if (!value) throw new Error("PluginSlotProvider is missing")
    return value
}
