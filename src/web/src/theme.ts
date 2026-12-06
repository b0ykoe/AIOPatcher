import {
  ActionIcon,
  Alert,
  Badge,
  Button,
  Card,
  createTheme,
  Modal,
  MultiSelect,
  NumberInput,
  Paper,
  PasswordInput,
  Select,
  TagsInput,
  Textarea,
  TextInput,
  Table,
  Tooltip,
  type CSSVariablesResolver,
  type MantineColorsTuple,
} from "@mantine/core";
import { TimeInput } from "@mantine/dates";

// Hinweistext unter dem Feld statt zwischen Beschriftung und Feld: So stehen Felder nebeneinander immer auf einer
// Linie, auch wenn nur eines einen Hinweis hat.
const inputWrapperOrder: ("label" | "input" | "description" | "error")[] = ["label", "input", "description", "error"];
const inputDefaults = { defaultProps: { inputWrapperOrder } };

// Tiefes Nachtblau statt Mantines Grau: Grundlage des "Vibrant"-Looks im dunklen Modus.
const night: MantineColorsTuple = [
  "#d5d7e6",
  "#b4b8cf",
  "#8f94b0",
  "#6a7090",
  "#454b6b",
  "#2c3150",
  "#1e2240",
  "#151933",
  "#0f1226",
  "#0a0c1a",
];

export const theme = createTheme({
  primaryColor: "violet",
  primaryShade: { light: 6, dark: 5 },
  fontFamily: "'Plus Jakarta Sans', system-ui, sans-serif",
  fontFamilyMonospace: "'JetBrains Mono', ui-monospace, monospace",
  headings: { fontFamily: "'Plus Jakarta Sans', system-ui, sans-serif", fontWeight: "800" },
  defaultRadius: "md",
  defaultGradient: { from: "violet.5", to: "grape.5", deg: 120 },
  colors: { dark: night },
  cursorType: "pointer",
  components: {
    TextInput: TextInput.extend(inputDefaults),
    PasswordInput: PasswordInput.extend(inputDefaults),
    Select: Select.extend(inputDefaults),
    MultiSelect: MultiSelect.extend(inputDefaults),
    NumberInput: NumberInput.extend(inputDefaults),
    Textarea: Textarea.extend(inputDefaults),
    TagsInput: TagsInput.extend(inputDefaults),
    TimeInput: TimeInput.extend(inputDefaults),
    // Kompakt (Styleguide): Innenabstand md, Tabellenzeilen eng
    Card: Card.extend({ defaultProps: { radius: "lg", withBorder: true, padding: "md" }, classNames: { root: "glass" } }),
    Paper: Paper.extend({ defaultProps: { radius: "lg" } }),
    Button: Button.extend({
      defaultProps: { radius: "md" },
      // "light" im dunklen Modus sonst fast deckend: durchscheinende Tönung mit feinem Rand.
      vars: (_theme, props) => {
        if (props.variant !== "light") return { root: {} };
        const color = `var(--mantine-color-${props.color ?? "violet"}-filled)`;
        return {
          root: {
            "--button-bg": `color-mix(in srgb, ${color} 14%, transparent)`,
            "--button-hover": `color-mix(in srgb, ${color} 24%, transparent)`,
            "--button-bd": `1px solid color-mix(in srgb, ${color} 35%, transparent)`,
            "--button-color": `var(--mantine-color-${props.color ?? "violet"}-light-color)`,
          },
        };
      },
    }),
    ActionIcon: ActionIcon.extend({ defaultProps: { radius: "md", variant: "subtle" } }),
    Badge: Badge.extend({ defaultProps: { radius: "xl", variant: "light" } }),
    Modal: Modal.extend({
      defaultProps: { radius: "lg", centered: true, overlayProps: { backgroundOpacity: 0.55, blur: 6 } },
      classNames: { content: "glass-strong", header: "glass-strong" },
    }),
    Tooltip: Tooltip.extend({ defaultProps: { withArrow: true, openDelay: 300 } }),
    Table: Table.extend({ defaultProps: { verticalSpacing: "xs", highlightOnHover: true } }),
    // Tabellen in Karten: Mantine haelt unter jeder Tabelle Platz fuer die seitliche Scrollleiste frei. Das sieht
    // aus wie ein Fehler, sobald eine Karte nur wenige Zeilen hat (Zeile klebt oben, unten bleibt Luft). Die
    // Scrollleiste legt sich jetzt beim Scrollen ueber die letzte Zeile, statt immer 12 px zu belegen.
    TableScrollContainer: Table.ScrollContainer.extend({ defaultProps: { scrollAreaProps: { offsetScrollbars: false } } }),
    // Hinweise dezent: durchscheinende Tönung mit farbigem Rand statt deckender Farbfläche.
    Alert: Alert.extend({
      defaultProps: { variant: "light", radius: "lg" },
      vars: (_theme, props) => {
        const color = `var(--mantine-color-${props.color ?? "violet"}-filled)`;
        return {
          root: {
            "--alert-bg": `color-mix(in srgb, ${color} 10%, transparent)`,
            "--alert-bd": `1px solid color-mix(in srgb, ${color} 40%, transparent)`,
            "--alert-color": `var(--mantine-color-${props.color ?? "violet"}-light-color)`,
          },
        };
      },
    }),
  },
});

export const cssVariablesResolver: CSSVariablesResolver = () => ({
  variables: {},
  light: { "--mantine-color-body": "#f5f4fb" },
  dark: { "--mantine-color-body": "#0b0d17" },
});
