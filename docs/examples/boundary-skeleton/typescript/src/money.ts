/**
 * Rounds a converted amount to two decimals, with midpoints away from zero.
 * Pure; no collaborators. The C# fixture uses the same policy, so both stacks
 * agree on ties; a plain `Math.round` would round negative midpoints up.
 */
export function convertToBase(amount: number, rate: number): number {
    const scaled = amount * rate * 100
    return (Math.sign(scaled) * Math.round(Math.abs(scaled))) / 100
}
