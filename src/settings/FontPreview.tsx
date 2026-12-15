// Settings → Appearance → Readability: a live preview of the editor and results-grid fonts (ARCHITECTURE §12 "Fonts"
// and §16). No Monaco instance: pre-split text in the current syntax colors, as SyntaxThemePicker draws its cards. Below it a
// DOM mini grid sized by gridMetrics and drawn with the grid's font stack. aria-hidden: the controls carry the meaning.
import { useSyncExternalStore } from "react";
import { useShallow } from "zustand/react/shallow";
import { roleColor, type SyntaxRole } from "../editor/syntaxTheme";
import { resolveDocumentAppTheme, resolveSyntax } from "../theme/resolve";
import { editorLineHeightPx, fontStack, gridMetrics, hasItalic, MONO_FALLBACK } from "../theme/fonts";
import { useFontStatus } from "../app/fontEffects";
import { useSettings } from "../store/settings";

function subscribeTheme(onChange: () => void) {
  const mo = new MutationObserver(onChange);
  mo.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme", "data-app-theme"] });
  return () => mo.disconnect();
}
const currentAppTheme = () => resolveDocumentAppTheme(document.documentElement).id;

type Tok = { text: string; role: SyntaxRole | "plain" };
const t = (text: string, role: Tok["role"] = "plain"): Tok => ({ text, role });

/** An italic comment, keywords, strings and numbers, then the glyphs that are easy to mix up. */
export const FONT_PREVIEW: Tok[][] = [
  [t("-- Orders shipped in the last 30 days", "comment")],
  [t("SELECT", "keyword"), t(" "), t("Id", "ident"), t(", "), t("Name", "ident"), t(", "), t("COUNT", "function"), t("(*) "), t("AS", "keyword"), t(" "), t("n", "ident")],
  [t("WHERE", "keyword"), t(" "), t("Note", "ident"), t(" "), t("!=", "operator"), t(" "), t("'O''Brien'", "string"), t(" "), t("AND", "keyword"), t(" "), t("Total", "ident"), t(" "), t(">=", "operator"), t(" "), t("10.50", "number")],
  [t("0 O o  1 l I |  ` ' \"  {}[]()  -> != <= >=")],
];

const ROWS: { id: number; name: string; note: string | null; shipped: string }[] = [
  { id: 1, name: "Ada Lovelace", note: null, shipped: "2026-11-30" },
  { id: 42, name: "Grace Hopper", note: "Left at the front desk, signed by the night porter", shipped: "2026-12-01" },
  { id: 1024, name: "Linus O'Neil", note: "0 O o 1 l I", shipped: "2026-12-06" },
];

export function FontPreview() {
  useSyncExternalStore(subscribeTheme, currentAppTheme, currentAppTheme);
  const s = useSettings(
    useShallow((x) => ({
      editorFontFamily: x.editorFontFamily, editorFontCustom: x.editorFontCustom, editorFontSize: x.editorFontSize, editorFontWeight: x.editorFontWeight,
      editorLineHeight: x.editorLineHeight, gridFontFamily: x.gridFontFamily, gridFontCustom: x.gridFontCustom, gridFontSize: x.gridFontSize,
      gridFontWeight: x.gridFontWeight, gridRowDensity: x.gridRowDensity, italicComments: x.italicComments, syntaxColors: x.syntaxColors,
    })),
  );
  const app = resolveDocumentAppTheme(document.documentElement);
  // Upright when Italic comments is off or the font has no italic face (never a synthetic slant).
  const syntax = resolveSyntax(s.syntaxColors, app, !s.italicComments || !hasItalic(s, "editor"));
  const g = gridMetrics(s);
  // What the grid really draws: a proportional font is refused there (src/app/fontEffects.ts), the default draws.
  const gridProportional = useFontStatus((f) => f.grid === "proportional");
  const gridFont = gridProportional ? MONO_FALLBACK : fontStack(s, "grid");
  const cell = { padding: `0 ${g.padding}px`, height: g.row, lineHeight: `${g.row}px` } as const;
  const cols = "minmax(0,6ch) minmax(0,14ch) minmax(0,18ch) minmax(0,11ch)";
  return (
    <div aria-hidden data-font-preview className="mt-2 rounded border border-line bg-bg overflow-hidden">
      <pre
        className="m-0 px-3 py-2 overflow-hidden whitespace-pre"
        data-font-preview-editor
        style={{ fontFamily: fontStack(s, "editor"), fontSize: s.editorFontSize, lineHeight: `${editorLineHeightPx(s)}px`, fontWeight: Number(s.editorFontWeight), fontVariantLigatures: "none" }}
      >
        {FONT_PREVIEW.map((line, i) => (
          <div key={i}>
            {line.map((tok, j) => {
              const style = tok.role === "plain" ? undefined : syntax.fontStyle[tok.role];
              return (
                <span
                  key={j}
                  data-role={tok.role}
                  style={{
                    color: tok.role === "plain" ? "var(--q-fg)" : roleColor(syntax.palette, tok.role, "var(--q-fg)"),
                    fontStyle: style?.includes("italic") ? "italic" : undefined,
                    fontWeight: style?.includes("bold") ? 700 : undefined,
                  }}
                >
                  {tok.text}
                </span>
              );
            })}
          </div>
        ))}
      </pre>
      <div
        data-font-preview-grid
        data-row-height={g.row}
        className="border-t border-line text-fg"
        style={{ fontFamily: gridFont, fontSize: g.font, fontWeight: Number(g.weight), fontVariantLigatures: "none", display: "grid", gridTemplateColumns: cols }}
      >
        {["Id", "Name", "Note", "Shipped"].map((h) => (
          <div key={h} className="bg-panel text-muted border-b border-r border-line truncate" style={{ ...cell, height: g.headerRow, lineHeight: `${g.headerRow}px`, fontSize: g.header, fontWeight: 600 }}>
            {h}
          </div>
        ))}
        {ROWS.map((r) => (
          <div key={r.id} className="contents">
            <div className="border-b border-r border-line text-right tabular-nums truncate" style={cell}>{r.id}</div>
            <div className="border-b border-r border-line truncate" style={cell}>{r.name}</div>
            <div className="border-b border-r border-line truncate" style={cell} data-cut={r.note && r.note.length > 18 ? "" : undefined}>
              {r.note ?? (
                // 5 px + the 1 px border: the grid chip's NULL_CHIP_PAD (6, src/results/ResultGrid.tsx), and the cell font as the grid draws the word; keep the two equal.
                <span className="inline-block px-[5px] rounded-[3px] border leading-none py-px" style={{ color: "var(--q-null)", borderColor: "var(--q-null)", fontSize: g.font }}>
                  NULL
                </span>
              )}
            </div>
            <div className="border-b border-line tabular-nums truncate" style={cell}>{r.shipped}</div>
          </div>
        ))}
      </div>
    </div>
  );
}
