// UI smoke, right-click: the grid's own menus on a column name, a cell and a row number, and the browser's menu, reload
// and print keys, which must do nothing over the app. Runs on the synthetic result sets of window.__bench.manyResultSets,
// so it needs no database. `errors` collects what is wrong; `shot` saves a screenshot.
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export async function contextMenuSmoke(page, errors, shot) {
  const bad = (text) => errors.push(`context menu: ${text}`);
  // Added after the app's guard, on the same target and phase: it sees whether the guard cancelled the browser's part.
  await page.evaluate(() => {
    window.__cancelled = null;
    window.__watch = (e) => { window.__cancelled = e.defaultPrevented; };
    for (const t of ["contextmenu", "keydown"]) window.addEventListener(t, window.__watch, true);
  });
  const cancelled = () => page.evaluate(() => { const c = window.__cancelled; window.__cancelled = null; return c; });
  const labels = () => page.evaluate(() => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].map((m) => m.getAttribute("aria-label") ?? ""));
  const rightClick = async (x, y) => {
    await page.mouse.click(x, y, { button: "right" });
    await sleep(300); // a scroll that the click caused has reached the menu by now
    return labels();
  };
  const close = async () => {
    await page.keyboard.press("Escape");
    await page.waitForFunction(() => !document.querySelector('[role="menu"]'), { timeout: 3_000 }).catch(() => bad("Escape did not close the menu"));
  };
  const pick = (name) => page.evaluate((n) => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((m) => m.getAttribute("aria-label") === n)?.click(), name);
  try {
    const grid = await page.evaluate(() => {
      const r = document.querySelector('[data-q-results] [data-testid="data-grid-canvas"]')?.getBoundingClientRect();
      return r && { x: r.x, y: r.y };
    });
    if (!grid) return bad("no grid is shown");
    const header = { x: grid.x + 60, y: grid.y + 13 }, cell = { x: grid.x + 60, y: grid.y + 40 }, rowNumber = { x: grid.x + 14, y: grid.y + 40 };

    let items = await rightClick(header.x, header.y);
    if (items.join("|") !== "Copy name|Sort ascending|Sort descending|Clear sort, Not sorted") bad(`a column name offers ${JSON.stringify(items)}`);
    if (!(await cancelled())) bad("the browser's menu opens on a column name");
    await shot("03y-grid-column-menu");
    await close();
    if (!(await page.evaluate(() => !!document.activeElement?.closest("[data-q-results] .q-grid-box")))) bad("after Escape the grid does not have the focus");
    await rightClick(header.x, header.y);
    await pick("Sort descending");
    await sleep(200);
    items = await rightClick(header.x, header.y);
    if (!items.includes("Sort descending, Sorted this way")) bad(`after Sort descending the menu offers ${JSON.stringify(items)}`);
    await pick("Clear sort");
    await sleep(200);

    for (const [what, at] of [["a cell", cell], ["a row number", rowNumber]]) {
      items = await rightClick(at.x, at.y);
      if (items.join("|") !== "Copy|Copy with headers") bad(`${what} offers ${JSON.stringify(items)}`);
      if (!(await cancelled())) bad(`the browser's menu opens on ${what}`);
      await close();
    }
    await page.mouse.click(cell.x, cell.y);
    await page.keyboard.down("Shift"); await page.keyboard.press("F10"); await page.keyboard.up("Shift");
    await sleep(200);
    items = await labels();
    if (items.join("|") !== "Copy|Copy with headers") bad(`Shift+F10 on a cell offers ${JSON.stringify(items)}`);
    else await close();

    // Places with no menu of their own: the browser's stays away.
    for (const sel of ["[data-q-panel-row]", "[data-q-results]", "button:disabled"]) {
      const at = await page.evaluate((s) => {
        const r = [...document.querySelectorAll(s)].map((el) => el.getBoundingClientRect()).find((b) => b.width > 0 && b.height > 0);
        return r && { x: r.right - 3, y: r.top + r.height / 2 };
      }, sel);
      if (!at) continue;
      await cancelled();
      await rightClick(at.x, at.y);
      const c = await cancelled();
      if (c !== true) bad(`the browser's menu opens on ${sel} (${c === null ? "the page got no event" : "not cancelled"})`);
      if ((await labels()).length) await close();
    }

    // Selected text keeps it on the text itself, not beside it; a disabled field has none.
    const at = await page.evaluate(() => {
      const box = Object.assign(document.createElement("div"), { id: "ctx-probe", innerHTML: "<p>one line</p><p>two</p><p>three lines</p><input disabled value='off'>" });
      Object.assign(box.style, { position: "fixed", left: "400px", top: "200px", width: "400px", zIndex: 99, userSelect: "text", background: "#fff" });
      document.body.append(box);
      window.getSelection().selectAllChildren(box);
      const two = box.children[1].getBoundingClientRect(), field = box.lastElementChild.getBoundingClientRect();
      return { text: [two.x + 5, two.y + two.height / 2], beside: [two.right - 20, two.y + two.height / 2], disabled: [field.x + 20, field.y + field.height / 2] };
    });
    for (const [what, want] of [["text", false], ["beside", true], ["disabled", true]]) {
      await cancelled();
      // The event alone, not a press: a press beside the text would drop the selection.
      const c = await page.evaluate(([x, y]) => {
        const e = new MouseEvent("contextmenu", { bubbles: true, cancelable: true, clientX: x, clientY: y });
        document.elementFromPoint(x, y).dispatchEvent(e);
        return e.defaultPrevented;
      }, at[what]);
      if (c !== want) bad(`selected text, ${what}: the browser's menu is ${c ? "cancelled" : "left"}`);
    }
    await page.evaluate(() => { window.getSelection().removeAllRanges(); document.getElementById("ctx-probe").remove(); });

    // With a palette open the app's shortcuts rest; reload and print must still not reach the browser, and its field keeps the menu.
    await page.keyboard.down("Control"); await page.keyboard.press("t"); await page.keyboard.up("Control");
    await page.waitForFunction(() => document.activeElement?.tagName === "INPUT", { timeout: 5_000 }).catch(() => bad("Ctrl+T opened no palette"));
    for (const [name, mod, key] of [["F5", null, "F5"], ["Ctrl+R", "Control", "r"], ["Ctrl+P", "Control", "p"]]) {
      if (mod) await page.keyboard.down(mod);
      await cancelled();
      await page.keyboard.press(key);
      const c = await cancelled();
      if (mod) await page.keyboard.up(mod);
      if (c !== true) bad(`${name} in the palette reaches the browser`);
    }
    const field = await page.evaluate(() => { const r = document.activeElement.getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; });
    await page.mouse.click(field.x, field.y, { button: "right" });
    if ((await cancelled()) !== false) bad("a text field lost the browser's Cut, Copy and Paste menu");
    await page.keyboard.press("Escape");
    await sleep(200);
  } catch (e) {
    bad(e.message);
  } finally {
    await page.evaluate(() => { for (const t of ["contextmenu", "keydown"]) window.removeEventListener(t, window.__watch, true); }).catch(() => {});
  }
}
