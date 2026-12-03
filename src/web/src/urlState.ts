import { useSearchParams } from "react-router";

// Filter und Suchfelder stehen in der Adresse: so übersteht die Auswahl ein Neuladen, der Zurück-Knopf des
// Browsers bleibt an der Seite (replace) und ein Link wie "/jobs?filter=failed" lässt sich weitergeben.
// Der Standardwert steht nie in der Adresse, damit sie kurz bleibt.

function useParam(key: string): [string | null, (value: string | null) => void] {
  const [params, setParams] = useSearchParams();
  const set = (value: string | null) =>
    setParams(
      (current) => {
        const next = new URLSearchParams(current);
        if (value === null) next.delete(key);
        else next.set(key, value);
        return next;
      },
      { replace: true },
    );
  return [params.get(key), set];
}

/** Auswahl aus festen Werten; was nicht in `allowed` steht (getippte Adresse), gilt als Standard. */
export function useUrlValue<T extends string>(key: string, fallback: T, allowed?: readonly T[]): [T, (value: T) => void] {
  const [raw, set] = useParam(key);
  const value = raw !== null && (allowed === undefined || allowed.includes(raw as T)) ? (raw as T) : fallback;
  return [value, (next: T) => set(next === fallback ? null : next)];
}

/** Suchfeld; leer heißt „nicht in der Adresse“. */
export function useUrlText(key: string): [string, (value: string) => void] {
  const [raw, set] = useParam(key);
  return [raw ?? "", (next: string) => set(next.trim() === "" ? null : next)];
}

/** Schalter, in der Adresse als "…?kev=1". */
export function useUrlFlag(key: string): [boolean, (value: boolean) => void] {
  const [raw, set] = useParam(key);
  return [raw === "1", (next: boolean) => set(next ? "1" : null)];
}
