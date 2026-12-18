import { createComponent, createContext, useContext } from "solid-js"

const PluginContext = createContext()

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
