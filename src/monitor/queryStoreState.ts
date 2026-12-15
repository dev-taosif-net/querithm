// The Query Store pane's data (B8), kept on the monitor model so switching panes does not read it again. Nothing is read
// until the pane is opened, and nothing again until the user asks: every read is a query on the monitored server.
import type { QueryStoreDatabase, QueryStorePlan, QueryStoreResult, QueryStoreView } from "../ipc/contract";
import { rpc } from "../ipc/client";

export interface QueryStoreChoice {
  database: string | null;
  view: QueryStoreView;
  orderBy: "duration" | "cpu" | "reads";
  recentHours: number;
  /** null = the sidecar's default (7 days, 1 day for a store over 1 GB). */
  baselineHours: number | null;
}

const message = (e: unknown) => String((e as Error)?.message ?? e);

export class QueryStoreState {
  databases: QueryStoreDatabase[] | null = null;
  more = false;
  listing = false;
  listError: string | null = null;
  choice: QueryStoreChoice = { database: null, view: "top", orderBy: "duration", recentHours: 1, baselineHours: null };
  result: QueryStoreResult | null = null;
  reading = false;
  error: string | null = null;
  plan: { planId: number; data: QueryStorePlan | null; error: string | null } | null = null;
  /** The newest choice's number: an answer to an older one is dropped. */
  private readNo = 0;
  private planNo = 0;

  constructor(private readonly monitorId: string, private readonly changed: () => void) {}

  /** The databases, once; `next` adds the following page, `again` starts over. */
  async list(how: "once" | "next" | "again" = "once") {
    if (this.listing || (how === "once" && this.databases)) return;
    const before = how === "next" ? this.databases ?? [] : [];
    this.listing = true;
    this.listError = null;
    this.changed();
    try {
      const r = await rpc("monitor.queryStoreDatabases", { monitorId: this.monitorId, after: before.at(-1)?.name ?? null });
      this.databases = [...before, ...r.databases];
      this.more = r.more;
      // The first readable one, so the pane opens with something to read.
      if (this.choice.database == null) {
        const first = this.databases.find((d) => d.state === "readWrite" || d.state === "readOnly");
        if (first) void this.choose({ database: first.name });
      }
    } catch (e) {
      this.listError = message(e);
    } finally {
      this.listing = false;
      this.changed();
    }
  }

  choose(patch: Partial<QueryStoreChoice>): Promise<void> {
    this.choice = { ...this.choice, ...patch };
    this.result = null;
    this.plan = null;
    this.error = null;
    this.planNo++;
    this.readNo++;
    this.reading = this.choice.database != null;
    this.changed();
    // One read at a time, always of the newest choice: the server works through a read it was sent, and one waiting behind
    // a slow one for too long is refused as "busy".
    return (this.running ??= this.readNewest().finally(() => { this.running = null; }));
  }

  private running: Promise<void> | null = null;

  private async readNewest() {
    for (let no = 0; no !== this.readNo; ) {
      no = this.readNo;
      const { database, view, orderBy, recentHours, baselineHours } = this.choice;
      if (database == null) continue;
      try {
        const r = await rpc("monitor.queryStore", { monitorId: this.monitorId, database, view, orderBy, recentHours, baselineHours });
        if (no !== this.readNo) continue;
        this.result = r;
        // The list may have said "not checked", or the store changed since.
        this.databases = this.databases?.map((d) => (d.name === r.store.name ? r.store : d)) ?? null;
      } catch (e) {
        if (no !== this.readNo) continue;
        this.error = message(e);
      }
      this.reading = false;
      this.changed();
    }
  }

  async openPlan(planId: number) {
    if (this.choice.database == null) return;
    const no = ++this.planNo;
    this.plan = { planId, data: null, error: null };
    this.changed();
    try {
      const data = await rpc("monitor.queryStorePlan", { monitorId: this.monitorId, database: this.choice.database, planId });
      if (no === this.planNo) this.plan = { planId, data, error: null };
    } catch (e) {
      if (no === this.planNo) this.plan = { planId, data: null, error: message(e) };
    }
    if (no === this.planNo) this.changed();
  }

  closePlan() {
    this.planNo++;
    this.plan = null;
    this.changed();
  }
}
