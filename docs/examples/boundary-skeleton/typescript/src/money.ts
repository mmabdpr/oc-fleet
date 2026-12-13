/** Rounds a converted amount to two decimals. Pure; no collaborators. */
export function convertToBase(amount: number, rate: number): number {
    return Math.round(amount * rate * 100) / 100
}
