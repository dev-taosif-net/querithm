// user-event for the heavy component tests (ProfileEditor, Settings › Fonts, Dialogs): the same calls, with no
// setTimeout between keystrokes or pointer actions (`delay: null`; user-event's default `delay: 0` still yields one
// macrotask per character). Those files type tens of characters into one large component per test; on a loaded
// machine every yielded macrotask waited behind other test files, and cases timed out at 5 s in full runs while they
// pass alone in about 1 s (docs/OPEN-ITEMS.md "Vitest gate"). Each direct call gets a fresh instance, as user-event's
// own direct API does, so no keyboard or pointer state carries from one call to the next.
import base from "@testing-library/user-event";

type Options = NonNullable<Parameters<typeof base.setup>[0]>;
type Api = ReturnType<typeof base.setup>;

const FAST: Options = { delay: null };

function fresh(): Api {
  return base.setup(FAST);
}

export const userEvent = {
  setup: (options: Options = {}): Api => base.setup({ ...FAST, ...options }),
  click: (...a: Parameters<Api["click"]>) => fresh().click(...a),
  dblClick: (...a: Parameters<Api["dblClick"]>) => fresh().dblClick(...a),
  tripleClick: (...a: Parameters<Api["tripleClick"]>) => fresh().tripleClick(...a),
  hover: (...a: Parameters<Api["hover"]>) => fresh().hover(...a),
  unhover: (...a: Parameters<Api["unhover"]>) => fresh().unhover(...a),
  type: (...a: Parameters<Api["type"]>) => fresh().type(...a),
  clear: (...a: Parameters<Api["clear"]>) => fresh().clear(...a),
  keyboard: (...a: Parameters<Api["keyboard"]>) => fresh().keyboard(...a),
  tab: (...a: Parameters<Api["tab"]>) => fresh().tab(...a),
  paste: (...a: Parameters<Api["paste"]>) => fresh().paste(...a),
  selectOptions: (...a: Parameters<Api["selectOptions"]>) => fresh().selectOptions(...a),
  deselectOptions: (...a: Parameters<Api["deselectOptions"]>) => fresh().deselectOptions(...a),
  upload: (...a: Parameters<Api["upload"]>) => fresh().upload(...a),
  pointer: (...a: Parameters<Api["pointer"]>) => fresh().pointer(...a),
};

export default userEvent;
