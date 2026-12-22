import { bindValue, useValue } from "cs2/api";

const inputLevel = bindValue<number>("landfillLifecycle", "inputLevel", 3);

export const useInputLevel = () => useValue(inputLevel);
export const materialPercent = (inputs: number) => [0, 0, 50, 100, 150][inputs] ?? 100;
export const financial = 1;
export const fee = (area: number, price: number) => Math.min(2_000_000_000, Math.ceil(area * price)).toLocaleString();
