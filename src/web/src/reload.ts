import { useEffect } from "react";

/**
 * Hält eine Seite von selbst aktuell: lädt beim Öffnen, dann im angegebenen Abstand und sofort, sobald der Reiter wieder
 * im Vordergrund ist. Liegt der Reiter im Hintergrund, ruht das Nachladen – ein Dashboard, das tagelang offen steht,
 * soll den Server nicht beschäftigen, und beim Zurückkommen zählt ohnehin nur der aktuelle Stand.
 *
 * `load` erfährt, ob es der erste Abruf ist (auch nach einem Wechsel der Site oder der Filter, weil sich `load` dann
 * ändert). Nur dann sollte ein Fehler den Inhalt der Seite ersetzen oder gemeldet werden: beim Nachladen bleibt der
 * letzte Stand stehen, sonst wäre die Seite nach einem kurzen Aussetzer leer oder voller Meldungen. Von Hand
 * aufgerufen (`load()` nach einer Änderung) gilt ein Abruf als erster.
 */
export function useReload(load: (first: boolean) => void, everyMs: number) {
  useEffect(() => {
    let first = true;
    const run = () => {
      load(first);
      first = false;
    };

    run();
    const timer = setInterval(() => {
      if (!document.hidden) run();
    }, everyMs);
    const onVisible = () => {
      if (!document.hidden) run();
    };
    document.addEventListener("visibilitychange", onVisible);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", onVisible);
    };
  }, [load, everyMs]);
}
