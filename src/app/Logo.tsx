// Brand mark (docs/brand/querithm-logo.svg): a Q built from table cells; the loose bottom-right cell is its tail.
// Transparent in every theme. `tile` keeps the app icon's padding (About, welcome); without it the mark is cropped
// tight so it stays legible at toolbar size.
import { useId } from "react";

/** The seven cells of the ring, clockwise from the top-left corner (the three outer corners are quarter circles). */
const RING =
  "M70 166 A96 96 0 0 1 166 70 V166 Z M186 70 H282 V166 H186 Z M302 70 A96 96 0 0 1 398 166 H302 Z " +
  "M302 186 H398 V282 H302 Z M186 302 H282 V398 H186 Z M70 302 A96 96 0 0 0 166 398 V302 Z M70 186 H166 V282 H70 Z";

export function Logo({ className, tile = false }: { className?: string; tile?: boolean }) {
  const id = `qlogo${useId().replace(/[^\w-]/g, "")}`; // url(#…) refs need a plain id
  const body = `${id}-body`;
  const tail = `${id}-tail`;
  return (
    <svg className={className} viewBox={tile ? "30 30 432 432" : "62 62 368 368"} aria-hidden>
      <defs>
        <linearGradient id={body} gradientUnits="userSpaceOnUse" x1="70" y1="70" x2="400" y2="400">
          <stop offset="0" stopColor="#38BDF8" />
          <stop offset="0.55" stopColor="#2F6FED" />
          <stop offset="1" stopColor="#1D4ED8" />
        </linearGradient>
        <linearGradient id={tail} gradientUnits="userSpaceOnUse" x1="326" y1="326" x2="422" y2="422">
          <stop offset="0" stopColor="#67E8F9" />
          <stop offset="1" stopColor="#06B6D4" />
        </linearGradient>
      </defs>
      <path fill={`url(#${body})`} d={RING} />
      <rect x="326" y="326" width="96" height="96" fill={`url(#${tail})`} />
    </svg>
  );
}
