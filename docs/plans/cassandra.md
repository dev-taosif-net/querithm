# Apache Cassandra support (Phase D8)

Status: **built and shown to users since 2026-12-25** (what each slice brought, with its evidence: end of §12; each requirement with its test: [completion audit](../AuditReport/cassandra-d8-completion-2026-12.md)). Written 2026-12-22 from six specialist reviews (driver and protocol, sidecar, CQL
language, UI/UX, security and recovery, tests and release) and a read of the code at `4c029d1`.

Goal: Apache Cassandra as the tenth engine. A user connects over TLS, browses keyspaces, writes CQL with completion and
runs it with paging and Cancel. Everything Cassandra cannot do safely is refused with a reason.

**No Cassandra server or driver was run for the first draft;** the spike (§10, 2026-12-23) then ran both and corrected it. Repo facts were read in the code. Driver and server facts come
from their source and docs (§18). A line marked **[S0]** was decided by the spike. File lines are from
`4c029d1`; search by name if they moved.

## 1. How to pick this up

1. Read [CLAUDE.md](../../CLAUDE.md), this file, and the ClickHouse rows of [ARCHITECTURE.md §16](../ARCHITECTURE.md#16-deviations-from-the-original-spec). ClickHouse is the closest precedent: own provider, no transactions, several refused features.
2. The owner's answers are in §3 (2026-12-23). The state of the work is at the end of §12.
3. Re-check the versions in §18, since they will have moved.
4. Build the slices of §12 in order. Each can merge alone while the engine stays hidden behind `dev.engines`.
5. When a slice ends, update its row in §12 and write anything left open to [OPEN-ITEMS](../OPEN-ITEMS.md).

## 2. What the first version does

| Area | First version | What the user reads where it is refused |
|---|---|---|
| Connect | One node, password or no sign-in, TLS (Verify full by default), SSH tunnel (S8) | See §8 for each refusal |
| Run CQL | Yes: paging, row limit, Cancel, `BEGIN BATCH … APPLY BATCH`, `USE`, parameters | – |
| Results | Every CQL type, lossless | – |
| Explorer, Script as | Keyspaces, tables, views, types, functions, aggregates, indexes, virtual tables | – |
| Completion, live checks | Yes, with partition and clustering keys | – |
| Consistency level, tracing | Profile option in S4; per tab in S7 | – |
| Transactions | Refused | "Cassandra has no transactions that can be rolled back: each statement takes effect when it runs. Use BEGIN BATCH … APPLY BATCH to send writes together." |
| Query plan | Refused | "Cassandra has no EXPLAIN, so there is no query plan to show." (S7 adds: "Turn on Tracing in Messages to see what a query did.") |
| Grid edit | Refused | "Grid edits are not available for Cassandra yet: UPDATE and INSERT create a row when none exists, the server does not say how many rows changed, and a failed set of edits cannot be undone." |
| Import | Refused | "Import into Cassandra is not available yet: rows with an existing key are overwritten without a warning, and a failed import cannot be undone." |
| Schema compare | Refused | "Schema compare is not available for Cassandra yet." |
| Data compare | Refused | "Data compare is not available for Cassandra yet: rows are stored in token order, so two tables cannot be read side by side in key order." |
| Find usages, rename | Refused | "Find usages and rename are not available for Cassandra yet. Cassandra itself can rename only primary key columns and the fields of a type." |
| Activity monitor | Refused | "The activity monitor is not available for Cassandra yet: each node reports only its own activity." |

Not claimed at all, because no fixture proves them: ScyllaDB, DataStax Enterprise, Astra DB, Amazon Keyspaces,
Azure Cosmos DB for Cassandra. If one is detected, the connection opens with a notice that Querithm is not tested with it.
DataStax HCD is not detected: nothing it says of itself is documented (looked up 2026-12-24), so it opens as Apache Cassandra.

## 3. Owner decisions

**Decided 2026-12-23** by the owner, all of them. "Why" is the reasoning the decision was taken on.

| # | Decided 2026-12-23 |
|---|---|
| O1 | Own CQL v4 client, if spike S0 passes its gate. If S0 rows 1–3 fail: spike the fallback as §10 says, choose by the numbers, and write why into §10 |
| O2 | Connect from Cassandra 4.0; CI on 4.1 and 5.0 |
| O3 | Only a `DELETE` whose text shows a range (`IN`, `<`, `>`, `token()`) counts as destructive |
| O4 | Default consistency `LOCAL_ONE` |
| O5 | If the Linux AppImage grows by more than 3 MiB: stop and ask the owner |
| O6 | Expose the engine (S11) only if S10 ends with every area Supported or Refused, with evidence. Otherwise it stays hidden behind `dev.engines`, with the reason written down |

The questions as they were put:

| # | Question | Recommended | Why | Needed before |
|---|---|---|---|---|
| O1 | Own protocol client, or the DataStax driver? | Own client, if S0 passes its gate (§4 D1) | The driver's model fights Core's pool, Cancel and SSH, and its source shows wrong-value paths | S3 |
| O2 | Lowest server version | Cassandra 4.0 to connect; 4.1 and 5.0 in CI | 4.0 brought server-side `DESCRIBE` and virtual tables. Its support ends when 6.0 ships, so check again at S1 | S1 |
| O3 | Is every `DELETE` confirmed as destructive? | Only a `DELETE` whose text shows a range (`IN`, `<`, `>`, `token()`) | The guard sees text, not the schema, so `WHERE pk = 1` may be one row or a whole partition. Asking on each one teaches people to click through. The strict choice is to ask always | S2 |
| O4 | Default consistency level | `LOCAL_ONE` | The DataStax driver's default. `LOCAL_QUORUM` is safer to read from but fails on more clusters | S4 |
| O5 | How much may the Linux AppImage grow? | Ask again above 3 MiB | v0.1.9's was 142.5 MiB of a 150 MiB limit | S4 |
| O6 | Expose the engine | After S10, as with the last three | Same process as ClickHouse, CockroachDB and TiDB | S11 |

## 4. Design decisions

**D1. Querithm speaks the CQL native protocol v4 itself.** One `CassandraConnection : DbConnection` is one TCP socket with
one request in flight. Fallback: an adapter over `CassandraCSharpDriver`.

| | Own v4 client (recommended) | Adapter over `CassandraCSharpDriver` 3.23.0 (fallback) |
|---|---|---|
| Fit with Core | One pooled connection = one socket, as every other engine | Needs one small `Cluster` + `Session` per `DbConnection`, at least two sockets each |
| Dials other nodes | Never: it has no discovery | Must be prevented with a load-balancing policy, an address translator and an auth provider |
| `USE` | Belongs to the connection | Belongs to the whole `ISession`; safe only with one session per connection |
| Cancel | We own the socket | `ISession` takes no `CancellationToken` |
| SSH on macOS | One connection per open, as PostgreSQL | Refused: the driver reconnects later |
| Values | Our decoder: a cell it cannot read ends the result with an error that names the column, never a guess | Whole page decoded at once; read in its source: a tuple over 7 elements should throw, a null int in a tuple should show as 0, an empty int as an earlier value |
| Limits on hostile replies | Ours to set | No frame-size check found; type nesting recurses without a limit |
| New dependencies | None | The driver plus LZ4, Newtonsoft.Json, System.Management, Dataflow and more; rooted whole for trimming |
| Cost | We own protocol code: a guess of 1,200–1,800 lines, not measured | Less code, more workarounds |

The case against our own client is real: it is a parser of untrusted bytes that we must maintain, and new sign-in
methods or types are ours to add. That is why S0 has a time box and a gate, and why S3 has a fuzz test.
Protocol v4 is enough: `ProtocolVersion.java` lists it on the 4.0, 4.1, 5.0 and 6.0 branches.

**D1 decided 2026-12-23: our own CQL v4 client.** The gate held on 4.1.12 and 5.0.9. All 84 types decode; of the values
cqlsh can print (208 on 5.0, 196 on 4.1) every one is the same, or differs for a reason found in cqlsh (Python's year range,
float rounding, blank for an empty int, a misread `vector<smallint>`). The 19 vector values cqlsh cannot read match the server's own
`to_json`. One million rows page through in 3.3 to 6.5 s, TLS 1.3 with full checks and password sign-in work, and Cancel returns
in 0.3 to 5 ms with the server busy or frozen. The driver's faults are real on 3.23.0: a null int in a tuple shows 0, an empty int shows a
value left over from another cell, a tuple of 8 throws, and one timestamp in year 10000 loses the whole page. The spike's
protocol, type and value code is about 1,000 lines, without the ADO.NET classes. The fallback was not spiked: rows 1–3 passed.

*The gate it had to pass:* choose our client only if, in S0, every value on the type sheet matches `cqlsh`, 1M rows page through, TLS and
password sign-in work, and Cancel ends a stuck read. Otherwise build the fallback; §4 D2–D9 and every later slice stay the same.

Rejected outright:
- The driver's own ADO.NET classes (`Cassandra.Data`): a static cluster cache keyed by cluster name can hand one profile another profile's login, `Cancel()` is empty, and `NextResult()` moves by one row.
- One shared session per profile: one tab's `USE` could redirect another tab's `TRUNCATE t`.
- Protocol v5 (more framing, nothing the first version needs) and compression.

**D2. Querithm connects and signs in only to the endpoint the profile names.** Addresses that a server sends
(`system.peers`, events) are data and are never dialled. This becomes a §13 rule with a test. The cost is no failover to
another node, and the UI says so.

**D3. A keyspace is both the database and the schema**, as MySQL's and ClickHouse's databases are (`NamespaceModel.Databases`,
`defaultSchema: null`).

**D4. A tab without a keyspace must never inherit one.** Cassandra has no way to leave a keyspace once a connection is in
one. Today `Pool.BorrowAsync(null)` returns any idle connection, and `SessionManager.MarkConnected` then adopts that
connection's database. For Cassandra an unqualified `TRUNCATE t` could then reach another tab's keyspace. Fix in slice P,
before the engine exists:
- Record what each connection was opened for. A **session** borrow that names no database takes only a connection that was opened with none and is still where it was right after opening.
- When the pool is full, replace an unsuitable idle connection inside its own slot, closing the old one outside the lock. `DiscardAsync` frees the slot, so another borrower could take it.
- A queued borrower can be handed any connection by `Return`. It must check it on waking and replace it the same way.
- TiDB does not report its current database (`DatabaseNotReported`), so there a used connection never qualifies.
- Leave helper borrows alone (`BlockingBannerService` passes null too): they would only cause needless sign-ins.
- Not affected: PostgreSQL and CockroachDB (a pool per database), file engines (one connection per tab), profiles with a default database.

**D5. `USE` works.** The server confirms it with a `Set_keyspace` result, so `CurrentDatabase` is always right, and
`ExecutionService` already reads it after each run. `CurrentDatabase` must keep its last answer after the socket closes:
otherwise `USE b; <long read>` plus Cancel puts the tab back in the old keyspace, and the next `TRUNCATE` goes there. The
webview needs two changes (§6). Two reviews proposed refusing `USE`; that was only needed for a
session shared by tabs, which D1 and the fallback both avoid.

**D6. The dialect is named `Cql`, the engine `Cassandra`.** A later CQL product can then share the dialect, as TiDB shares MySQL's.

**D7. Never retry.** No automatic retry or speculative run: a counter update or list append could apply twice.

**D8. Write timestamps come from the server.** A client clock that runs behind makes a write lose without an error.

**D9. No sign-in is an empty user name** under `AuthKind.Password`, as PostgreSQL does for trust. A server that then asks for a
password gets the normal sign-in error. Since 2026-12-27 the dialog also offers `AuthKind.None` ("None"): under `Password` such a
server's profile was asked for a password that was then not sent.

## 5. Sidecar

### 5.1 New project `sidecar/Querithm.Providers.Cassandra/`

| File | Holds |
|---|---|
| `CassandraFrames.cs` | Frame header, reader and writer, size limits |
| `CassandraTypes.cs` | Type descriptions, including the custom class names v4 uses for newer types; a depth limit |
| `CassandraValues.cs` | Value decoding, CQL literal text for nested values, parameter encoding |
| `CassandraReplies.cs` | Consistency levels, RESULT replies |
| `CassandraConnection.cs`, `CassandraCommand.cs`, `CassandraDataReader.cs` | The ADO.NET classes |
| `CassandraConnections.cs` | Profile to settings, tunnel, connection strings |
| `CassandraTls.cs`, `CassandraErrors.cs`, `CassandraProduct.cs` | Certificate checks, error mapping, product detection |
| `CassandraProvider.cs` | `IDbProvider` |
| `CassandraCatalog.cs`, `CassandraMetadata.cs`, `CassandraScripter.cs` | Reading `system_schema`, the object tree, CREATE scripts (S5) |
| `CassandraTraces.cs` | Query tracing: what the server wrote about a run (S7) |
| `CassandraUnavailable.cs`, `CassandraSelfTest.cs` | Refusals (one place, as ClickHouse); `cassandra ok` in the trimmed build |

Requests needed: OPTIONS, STARTUP, AUTH_RESPONSE, QUERY, PREPARE, EXECUTE. A user's batch travels as text in QUERY.

### 5.2 `IDbProvider` answers

Members not listed here keep their default, where they have one. These have none and need a plain implementation:
`Language`, `Metadata`, `Scripter`, `Product`, `ServerVersion`, `RouteThrough`, `TunnelTarget`, `BuildConnectionString`,
`TranslateException`, `SessionOptionsSql`, `GetColumnHint`, `ReadAsString`, `IsPlanResultSet`, `GetCapabilitiesAsync`.

| Member | Answer |
|---|---|
| `Traits` | Name "Cassandra"; port 9042; `DefaultDatabase` and `DefaultSchema` null; auth Password only; location Server; `NameMatch` ordinal; `ReadsRemainingRows` false |
| `DatabaseScopedConnections`, `LifetimeFor` | false; `Pooled` |
| `StopOnBatchError` | true |
| `CloseAbortsCommand` | true: closing our socket ends the read |
| `FeatureRefusal` | null only for `ChangeDatabase` |
| `Plans` | Refuses both modes |
| `DataEdit`, `Import`, `Transactions` | `CassandraUnavailable`. `Transactions.StateAsync` answers `None`; anything else makes the pool discard the connection |
| `ParseConnectionString`, affinity | The DataStax driver's keys: `Contact Points`, `Port`, `Default Keyspace`, `Username`, `Password`. The first contact point is used and the rest are named in a note. Affinity only when `Contact Points` is present, so no MySQL or PostgreSQL string is taken |
| `Trace`, `Debugger`, `Activity`, `SchemaCompare`, `DataCompare`, `RenameScripts`, `References`, `LinkedServers` | null |
| `ValidateProfile` | Server location, one host, password sign-in, the TLS modes of §8 |
| `OpenAsync` | Connect, TLS, sign in, read `system.local` once, then `USE` if a keyspace is named. All under the caller's token and the profile's timeout |
| `ChangeDatabaseAsync` / `CurrentDatabase` | `USE "ks"` / the last `Set_keyspace` the server sent |
| `GetSpidAsync` | null |
| `ValidateAsync` | `SELECT release_version FROM system.local` |
| `ColumnSchema`, `DescribeColumns` | From the result's metadata (§5.4) |
| `ResultOrigins` | None until grid edit |
| `AddParameter` | Keeps the text. It is synchronous, so the command prepares and converts to each marker's type inside `ExecuteReaderAsync` |
| `SubscribeMessages` | Server warnings, and the notices of §5.3. Drop the warning that `USE` with prepared statements is an anti-pattern: Querithm prepares, not the user |
| `Cancel` / `IsCancelError` | §5.3 |
| `OutcomeUnknown` | True for a write timeout, a write failure, a truncate error (0x1003) and an unknown condition (0x1700). A connection lost after a write was sent is seen by Core in a run (ARCHITECTURE §7) and by `CassandraErrors.Unanswered` in an import |
| `OutcomeKnown` | Needs an own answer, since our errors carry no SQLSTATE: true for any other ERROR frame, and for a request that was never sent |
| `ListDatabasesAsync` | `system_schema.keyspaces` and `system_virtual_schema.keyspaces`, system ones marked |

### 5.3 Running a statement

- **One statement per request.** The splitter (§6) gives `BEGIN BATCH … APPLY BATCH` as one. Every request ends with a newline (a `--` or `//` comment at the very end is a syntax error), and a text without a token is never sent.
- **Paging.** Ask for `min(page size, rows still allowed + 1)`, so the row limit costs at most one extra row. The provider is not told the limit today; the new method in §5.6 hands it over. Follow only the "more pages" flag: a short or empty page is not the end. The page size is not fixed (for an aggregate see §10.3): the first page asks for 10 rows, then `next = clamp(min(4 MiB / bytes per row of the last page, ask × 10), 1, 5000)`. A page of 1,000 rows of 1 MB took a node with a 1 GB heap out of memory (§10). The page buffer is given back between pages.
- **Affected rows** are -1. The UI already says "The statement returned no result set."
- **Cancel.** The protocol has no cancel message. Between pages Cancel simply stops asking. When a lightweight transaction was answered before the Cancel, the run says: "The statement had already run when it was cancelled: its condition was met and the write is applied." (or, as always, that it was not applied). In the middle of a page it closes the socket and the pool drops the connection. The run says: "Stopped waiting. Cassandra has no cancel command, so the server may still finish this request." For a write it adds: "The write may still be applied, also after this message, and it can then replace a change you make now. Wait a moment and check before running it again." (S0: a cancelled batch landed up to 310 ms after the socket closed and replaced a newer write in 20 of 20 runs.)
- **Timeout.** The profile's command timeout, by our own timer, with the same ending as Cancel.
- **After DDL**, compare `schema_version` across nodes for up to 10 s and warn if they do not agree yet. This reads `system.peers`; it does not dial them.
- **Lightweight transactions** (`IF …`): the `[applied]` row is a normal result. When it is false, add the warning "Not applied: the condition was not met.", and "The result shows the current values." only when the result has more columns than `[applied]` (it comes alone when the row does not exist). A failed conditional batch does not give one row per statement. It gives one row for each existing row its conditions look at, also where that row's own condition held: `[applied]`, the primary key and the columns of the conditions (the whole row with `IF [NOT] EXISTS`). Two statements on one row give one row, an unconditional statement gives none, and `[applied]` comes alone when none of the rows exists (measured on 5.0.9 and 4.1.12, `CassandraClientTests.A_failed_conditional_batch_answers_with_the_rows_its_conditions_look_at`).

### 5.4 Types to Arrow

| CQL | Sent as |
|---|---|
| boolean, tinyint, smallint, int, bigint, counter, float, double | Native numbers |
| text, varchar, ascii | Text, `LargeText` |
| blob | Binary |
| uuid, timeuuid | Guid |
| inet | Text |
| timestamp | `DateTimeOffset` in UTC (`ColumnShape.ReadOffset`); see below |
| date | Date; see below. Years run to ±5.8 million |
| time | Text: CQL has nanoseconds, Arrow's time here has microseconds |
| duration | Text such as `1mo2d3h` |
| decimal, varint | Exact text marked numeric. A huge scale stays in scientific form: never expand zeros a server asked for |
| list, set, map, tuple, UDT, vector | `LargeText` holding a CQL literal |
| unknown custom type | Hex, with its type name |

An Arrow column has one type, sent before its rows, so a single cell cannot turn into text. A timestamp or date outside
.NET's years 1–9999 therefore ends the result with an error that names the column and says to select it as text
(date: `CAST(c AS text)`; timestamp: `toUnixTimestamp(c)`, because the server's own text drops the sign before year 1). Never show a wrong or empty value instead.

`null` and an empty value differ for non-text types; the decoder keeps them apart. An empty non-text value has one literal, `blobAsInt(0x)` and so on (the snake_case names exist only on 5.0). A decimal outside double's range has no literal: bind it.

### 5.5 Metadata

- Source: `system_schema.*` and `system_virtual_schema.*`. A hash of each object's rows is its change stamp. The table's `id` is not one, since an `ALTER` keeps it.
- Kinds: materialized view → View with a note; UDT → Type; function and aggregate → Func (aggregate with a note); virtual table → Table with "this node only". **No new `ObjectKind`.**
- The primary key is a real unique key (`Primary`, `Unique`, `Pk`). Secondary and SAI indexes are `NotAKey`.
- New, additive: `SnapColumn` gets a key role (partition, clustering, static), its position and the clustering direction. Completion, checks and the explorer need it, so the store needs one migration.
- Never send `COUNT(*)`. Row counts are left empty.
- Script as CREATE: the server's `DESCRIBE`, a plain statement for any role on 4.1 and 5.0. A table's answer is followed by its indexes: take the row by type and name. Names come CQL-quoted; a virtual table's text is inside `/* Warning … */`.
- A role without grants reads all of `system_schema` (every keyspace), but not `system_views` (§10.5).

### 5.6 Changes in shared code

| Where | Change | Slice |
|---|---|---|
| `Core/Sessions/Pool.cs`, `SessionManager.cs` | D4 | P |
| `Core/Execution/ExecutionService.cs` | A typed write whose outcome is unknown says so. Today only import asks `OutcomeUnknown` | P |
| `Contract/Core.cs` | `Engine.Cassandra`, `Dialect.Cql`, both appended; then `pnpm gen:contract` | S4 |
| `Core/Sessions/ProfileRules.cs` | `EngineName`; option `cassandraConsistency` with a fixed list of values | S4 |
| `Contract/Providers/` | The certificate check in `ClickHouseConnections` moves here and is shared | S3 |
| `Contract/Metadata.cs`, `Core/Store/` | Key role and its migration | S5 |
| `Contract/Providers/IDbProvider.cs` | A default method that hands a command its `ExecuteOptions`, called next to `PrepareCommand`; S4 uses only `MaxRows` | S4 |
| `Contract/Queries.cs` | `ExecuteOptions.Consistency`, `SerialConsistency`, `Tracing` | S7 |
| `Host/`: `EngineSetup`, `Program` (self-test), `LanguageWarmup`, csproj roots | Register the engine, in `BehindFlag` | S4 |

## 6. CQL language

**A new tokenizer.** Reusing the PostgreSQL or ClickHouse one is a guard bypass: both nest comments and CQL does not, so
`/* /* */ DROP TABLE t` would hide the `DROP`.

| Rule | CQL |
|---|---|
| Comments | `--`, `//`, `/* */`, not nested |
| Strings | `''` doubled, no backslash; `$$ … $$` with no tag |
| Names | ASCII letter first, then letters, digits, `_`; folded to lower case; `"x"` keeps case |
| Constants | uuid, `0x…`, durations (`1h30m`, ISO `P…`), `NaN`, `Infinity` |
| Bind markers | `?` and `:name`. A `:` inside `{ … }` separates a map entry, so `{'k':now()}` is not a parameter; a second `:` in a row starts one (`{'k'::v}`) |

- **Projects.** `Querithm.Intelligence.Cassandra/`: `CqlTokenizer` (emits the shared `PgToken`), `CqlStatement` (one flat reader: verb, table, clauses, columns), `CqlKeywords`, `CassandraLanguageService`, `CqlCompletion`, `CqlChecks`, `CqlBuiltins`. CQL has one table per statement, so the join-and-scope model in `Querithm.Intelligence.PgSql` is not used.
- **Splitting.** On `;`, except that `BEGIN [UNLOGGED|COUNTER] BATCH` runs to `APPLY BATCH`. An unclosed batch is refused: "This BEGIN BATCH has no APPLY BATCH, so nothing was sent."
- **Guard.**

| Statement | Result |
|---|---|
| `DROP`, `TRUNCATE`, `ALTER`, `CREATE OR REPLACE` | Destructive |
| `DELETE` with a range | Destructive (O3), new rule `deleteRange` |
| Statements inside a batch | Each one classified |
| `INSERT`, `UPDATE` with `WHERE` | A write: first-run confirm on Production only |
| Unknown first word | Not parsed, so Production asks |

- **`ReadEffect`** (`IDialectService`, no default since slice P): INSERT, UPDATE, DELETE, a batch, TRUNCATE and DDL are `Write`; SELECT, USE, DESCRIBE and LIST are `None`; an unknown verb is `Possible`. Cassandra joins `OutcomeUnknownTests.Of` in S4. Core's texts for a cut write do not say that a cancelled write can land later: S4 lets the provider add §5.3's text.
- **cqlsh commands are not CQL.**

| Command | Answer |
|---|---|
| `DESCRIBE` | Sent to the server |
| `CONSISTENCY`, `SERIAL CONSISTENCY`, `TRACING`, `PAGING` | Refused, naming the Querithm setting |
| `COPY` | "COPY is a cqlsh command, not CQL. Run it in cqlsh, or export the results from the grid." |
| `SOURCE` | "SOURCE is a cqlsh command. Open the file in a tab instead." |
| `CAPTURE` | "CAPTURE is a cqlsh command. Export the results from the grid instead." |
| `LOGIN` | "LOGIN is a cqlsh command. Use another connection profile to sign in as a different role." |
| `EXPAND`, `SHOW`, `HELP`, `EXIT`, `CLEAR` | Refused as cqlsh commands |

- **Completion.** One new trait, `singleTableQueries`, turns off aliases, joins, subqueries, `UNION`, `HAVING` and `WITH`; no scattered `dialect === "cql"` tests for these (other facts of the language, such as its words and comments, do ask for the dialect where they stand). Cassandra help: partition key columns first in `WHERE`, then clustering columns in order; only clustering columns in `ORDER BY`; no key columns in `SET`; `USING TTL/TIMESTAMP`, `IF [NOT] EXISTS`, `PER PARTITION LIMIT` where they belong. `ALLOW FILTERING` is never the first suggestion.
- **Live checks**, silent when unsure: unknown table or column; `WHERE` without the full partition key on a table with no index, no `token()` and no `ALLOW FILTERING` (silent on `system_views`, `system_virtual_schema` and every keyspace of `system_virtual_schema.keyspaces`: 5.0 filters virtual tables without it); `ORDER BY` on a column that is not a clustering column; `SET` on a key column.
- **Built-ins.** The server lists only user functions, so ship `Catalog/Data/cassandra.json` with a first version per function, checked by an integration test.
- **`USE` in the webview.** Two gaps to close: `useSchemaAt` (`providers.ts`) answers nothing when the tab has no database, which is normal here, so a not yet run `USE ks;` gives no completion; and the `USE` banner in `QueryTab.tsx` compares names without case, so `USE "Shop"` on `shop` shows nothing.
- **Formatter.** `sql-formatter` has no CQL, but its `formatDialect` takes a custom one. Compare tokens before and after; on any difference return the text unchanged.
- **Cassandra 6 transactions** (`BEGIN TRANSACTION`): refused. "Cassandra 6 transactions (BEGIN TRANSACTION) are not supported in Querithm yet. Use BEGIN BATCH, or IF conditions on a single statement."

## 7. UI

**Traits** (`src/engines.ts`):

| `DIALECTS.cql` | | `ENGINES.cassandra` | |
|---|---|---|---|
| label, language | `CQL`, `cql` | label / short / list | `Apache Cassandra` / `Cassandra` / `Cassandra` |
| `defaultSchema` | null | badge | `CA` |
| `quote` | double quote | port, auth, user | 9042, `password`, `cassandra` |
| `regularIdentifier` | `/^[a-z][a-z0-9_]*$/` | `defaultDatabase` | null |
| `identifierFold` | `lower` | `actualPlan` | `none` |
| `stringLiteral` | single quoted | `locations` | `["server"]` |
| `useStatement` | true | `hidden` | false since S11 |
| `dollarQuotedBodies` | false: a `$$` body is Java, not CQL | every other flag | false or null |

New traits for every engine: `databaseNoun` ("database" or "keyspace"), `consistency`, `queryTracing`. Plan is greyed by the
existing capability `Capabilities.EstimatedPlan`, not by a trait.

- **Connection dialog.** "Host" takes one node; a list is refused with "Querithm connects to one node. Enter one address." Hint: "Querithm uses only this node. If it goes down, choose another." "Database" becomes "Keyspace", optional. No datacenter field: with one node there is nothing to choose.
- **Explorer.** Key columns read `uuid · partition key 1`, `timestamp · clustering ↓`, `text · static`: words, not colour alone. "Select top" writes `SELECT * FROM ks.t LIMIT 100;`, on three lines. "Count rows" is refused: "Counting reads every partition on the cluster. Run SELECT COUNT(*) yourself if you need it." The INSERT template says "INSERT replaces an existing row with the same primary key". Counter tables get only an UPDATE template.
- **Plan wording.** `runRefusal.ts` `estimatedPlanOnly` says "… shows the estimated plan only" until the capabilities are known: wrong for an engine without any plan (S4).
- **Toolbar.** Tx and Plan are greyed with the sidecar's reason. Today `TxSlot` never reads `caps.transactions`, so ClickHouse shows a Tx button that fails; slice P fixes both. S7 adds a consistency chip beside the row limit and a Tracing toggle in Messages (off by default: it costs work on the cluster).
- **Results.** Collections, UDTs and vectors open in the cell viewer as CQL literals. "Fetch all rows" says "Runs the query again and reads every page." "Copy as IN" quotes every value that is not a number, which is wrong CQL for uuid, duration and blob: write those bare, and refuse collections.
- **ER diagram.** Shows the tables, and says "Cassandra has no foreign keys, so no links are drawn."
- **Production dialogs.** TRUNCATE: "Removes every row of {table} on all replicas. There is no transaction to roll back." Never promise a snapshot; that is a server setting. Write confirmations add "Each write takes effect at once and cannot be rolled back."
- **Mark.** Our own shape (a ring of nodes, colour `#4d8b31`), not the Apache logo, whose use needs approval. `engineMarkColors.test.ts` has the final word on the colour.

Tables that will **not** fail to compile and must be checked by hand: every `Partial<Record<Engine|Dialect, …>>` (`git grep "Partial<Record<"`; among them `menus.ts`, `TabIdentity.tsx`, `follow.ts`, `levelNames.ts`, `expressionStart.ts`, `typeFamily.ts`, `breadth.ts`, `scanner.ts`), and every `dialect ===` chain. Checked by hand on 2026-12-24, table by table: nothing missing ([completion audit](../AuditReport/cassandra-d8-completion-2026-12.md), row 7-22).

## 8. Security (§13)

- **TLS.** Verify full by default, on 9042; also Verify CA, Require (warned: the password can be read by someone in the middle; under Encryption and beside both offers to switch to Require after a refused certificate) and Disable. Never fall back to plain text, and never fetch a certificate from an address the server's certificate names (.NET does by default). Cassandra ships with client encryption off, so this error is common: "This server did not answer with TLS. Cassandra ships with client encryption off. Turn it on in cassandra.yaml, or choose Disable: your password and data then travel unencrypted." "Prefer" is refused: "There is no "prefer TLS" for Cassandra: choose Verify full, Verify CA, Require or Disable."
- **Disable against a TLS-only server.** The server closes the socket without a reply: "The server closed the connection without an answer. It may accept only TLS: choose Verify full."
- **Password.** Sent only after TLS is settled, only to the profile's endpoint, and only for sign-in methods we know. Otherwise: "This server asks for a sign-in method Querithm does not support. Only user name and password work."
- **Hostile replies.** Limits on frame size (the protocol allows 256 MB), column count, type depth and cell size, each with a test. Lengths from the server never size a buffer unchecked: the buffer grows as bytes arrive (a page of 10 rows can rightly reach 160 MB). An error may come on stream 0 instead of the request's. Paging state is opaque, never stored or logged.
- **Redaction.** `PASSWORD = '…'` and `HASHED PASSWORD = '…'` should already be covered; test it. Add `OPTIONS = {'password': '…'}`, `LOGIN user 'pw'`, `$$…$$` values and `//` comments.
- **Logs.** No query text and no row values.
- **SSH (S8, done).** One socket per open and none to cancel, so the forward admits it on macOS too, as for PostgreSQL. Verify full checks the server's own name.
- **Not in the first version:** client certificates ("Client certificate: signing in with a client certificate is not available for Cassandra yet."), Astra bundles ("Querithm cannot open an Astra secure connect bundle yet."), Kerberos, AWS SigV4.

## 9. When things fail

| Failure | The user reads | Connection |
|---|---|---|
| Node down at open | Host and port could not be reached | – |
| Node lost mid-page | The rows so far, that the rest was not read, and at the end: "Querithm uses only this node. If it is down, choose another address in the connection's settings." Every lost connection ends with these two sentences; a Cancel, a timeout and a refused statement do not. A loss in the check after a schema change is told by the next statement of the run, if there is one: the change itself is done | Dropped |
| Write timeout, write failure, or connection lost after a write was sent | "The write may or may not have been applied. Check before running it again." For a batch: some of it may be applied. After Cancel or a command timeout: §5.3's text | Kept on a server reply, dropped on a lost socket |
| Not enough replicas | Refused by the server, with replicas needed and alive. Not retried. A statement or unlogged batch over several partitions may be partly written; the message says so | Kept |
| Read timeout | Timed out; no data changed | Kept |
| Cancel or command timeout | §5.3 | Kept between pages, else dropped |
| Nodes disagree after DDL | Done, but not every node has it yet | Kept |
| No clear answer to `USE`, or one that names another keyspace | The server sent a reply Querithm cannot read; the next run opens in the last keyspace it confirmed | Dropped |
| Password changed or expired | Sign-in failed | Dropped |
| SSH tunnel lost | The connection's error with the sentence about the node, then "The SSH tunnel closed. The next run opens it again." | Dropped |
| Node not reachable from the SSH server | "The connection closed before host:port answered. The SSH server may not reach that address: …" No advice about encryption | – |
| Malformed or oversized reply | The server sent a reply Querithm cannot read | Dropped |
| Sidecar stops or restarts | §4 of the architecture, as for every engine | – |

Every row gets a test with the fake server, and each write must be seen **exactly once** by it.
Every wait carries the caller's token or a limit; no new `CancellationToken.None`.

## 10. Spike S0 (done 2026-12-23, never merged)

Run on throwaway `cassandra:5.0.9` and `cassandra:4.1.12` containers (1 GB heap, 2 GB limit) on a machine shared with
other test runs: the times are noisy (up to about 2×), the yes/no answers are not. §13 is measured again in S9. **O1: our own client**
(§4 D1); rows 1–3 passed, so the fallback was not spiked.

### 10.1 Answers

| # | Question | Answer (2026-12-23, 5.0.9 and 4.1.12) |
|---|---|---|
| 1 | Do our decoded values match the server's? | **Yes, on both.** 5.0: 227 values compared with cqlsh: 166 same text, 28 same value in other notation, 14 explained faults of cqlsh, 19 vectors cqlsh cannot read (all 19 equal the server's `to_json`), 0 wrong. 4.1: 196 compared: 157 / 26 / 13 / 0 / 0 wrong. Raw bytes are the same on both versions for every shared case |
| 2 | TLS, password, 1M-row paging | **Yes, on both.** TLS 1.3. Verify full with our CA connects by 127.0.0.1 and localhost; unknown CA and wrong host name are refused; Verify CA accepts a wrong name; wrong password is 0x0100. 1M rows: 5.0 plain 3.3–6.5 s, TLS 4.65 s; 4.1 plain 4.2–4.6 s, at 5,000 a page. A sign-in costs 70–120 ms on 5.0, 120–290 ms on 4.1 (password hashing on the server) |
| 3 | Does Cancel end a stuck read? | **Yes: our call ends 0.3–5 ms after the socket closes**, also with the server process frozen (4.5 ms, tried on 5.0). **The server does not notice.** It works on to the statement's own end or its own timeout: `COUNT(*)` over 1M rows 1.2–3.0 s more (4.1: 2.0–2.2 s), a filter scan 0.35–0.75 s more, an aggregate that would run past the limit 8.9 s more (`range_request_timeout` 10 s). A cancelled `COUNT` can thus hold a read thread for about 10 s |
| 4 | Are the driver's faults real? | **Yes, all three, on both versions.** Null int in a tuple → 0; tuple of 8 → `MissingMethodException`; empty int → stale bytes (4, 7 or 1234); empty bigint, uuid and timestamp the same; empty decimal, decimal scale 40 and timestamp year 10000 throw and lose the page. Also: 143–153 ms per extra Cluster + Session, 8 extra DLLs |
| 5 | How does v4 describe nested types? | §10.2. Only duration, vector, composite and other custom classes come as class names, at any depth; list, set, map, tuple and UDT come as native codes with field names. `frozen` is never sent. Same bytes on 4.1 and 5.0 |
| 6 | Best page size | **Not a fixed one: start at 10, grow ×10 up to 5,000, and aim at 4 MiB per page.** §10.3. A large fixed size can bring a node down: one page of 1,000 rows of 1 MB ran the 5.0 node (1 GB heap) out of memory and the read failed, and a page of 100 such rows took 49 s on 4.1 |
| 7 | Can a cancelled write land after the next statement? | **Yes, and it wins.** A cancelled 300-row batch replaced a later overwrite in 20 of 20 runs when the overwrite came within 20 ms, 2–6 of 20 at 100 ms, and 20 of 20 on a newly opened connection. Its write time is 59–310 ms after our socket closed. Single-row inserts: 0 of 100. A logged batch over 400 partitions never arrived in 0–2 of 20 runs, and was seen half applied in 2 of 200 runs, both on 4.1. §5.3 has the text |
| 8 | Is a comment at the end of a request an error? | **Yes.** `-- x`, `// x` and `--` with no line end give 0x2000 "mismatched character '<EOF>' expecting set null". With `\n` or `\r` after them they are fine, and `/* x */` at the end is fine. An unclosed `/*`, an empty text and a text of comments only are errors. **Add `\n` to every request; never send a statement without a token** |
| 9 | Tokenizer parity | 177 probes, **the same answer on both versions for all of them** (104 parse, 73 do not). §10.4 |
| 10 | Is the missing-partition-key check ever wrong? | **Only on virtual tables of 5.0**, where filtering needs no `ALLOW FILTERING`: 12 false alarms in 113 statements. 4.1: 0 in 103, virtual tables included. Static columns, `IN`, `token()`, multi-column relations, views, old indexes, SASI and SAI: never wrong. **Ship it, silent on `system_views`, `system_virtual_schema` and any keyspace listed in `system_virtual_schema.keyspaces`** |
| 11 | What can a read-only role read? | §10.5. All of `system_schema`, `system.local`, `system.peers`, `system_virtual_schema`, `system_traces` and every `DESCRIBE`, also for keyspaces it has no rights on. Not `system_views.*` |
| 12 | Memory, start, 600 tables | **Memory:** 1.41–1.43 GiB (4.1) and 1.56–1.66 GiB (5.0) right after start; 1.76 and 1.94 of 2 GiB after the load tests. Both nodes fit in 4 GB. **Start:** 5.0 five cold starts: port open after 63–72 s, sign-in after 73–80 s; 4.1 two: 64–68 s and 75–80 s. **With three start options: 8–11 s until sign-in** (§10.6). **600 tables of 15 columns:** 314 s on 5.0, 250 s on 4.1 (about 0.5 s each; 8 connections do not help: 334 and 237 s). **With schema flushing off: 200 tables in 3.7 s and 3.9 s**, over 8 connections 2.5 s and 2.8 s. The metadata of 600 tables reads in 54–84 ms (9,000 columns, 532 KiB, one query). **S1 fixture:** first start with roles and 1M rows until healthy 58 s (5.0) and 47 s (4.1), later starts 13 s, 1.66–1.68 GiB each. 600 tables with schema flushing off, then `nodetool flush` and a restart: 18.4 s + 1.9 s + 20 s, all there afterwards. **S8 cluster:** three 5.0.9 nodes with a 512 MB heap: 1.08–1.09 GiB each right after start, 1.06–1.14 GiB during and after the suite, about 3.3 GiB together (limit 1.5 GiB each); 306 s until all three are healthy, since they join one after another **S9:** the 615 tables of the fixture made with schema flushing off, both nodes at once: first start on empty volumes healthy after 162 s (5.0) and 150 s (4.1), later starts 37–51 s; 1.86 and 1.66 GiB right after the first start, 1.67–1.68 and 1.52–1.56 GiB after the measured runs |

### 10.2 How v4 describes types, and value bytes the spec does not say

Native codes: 0001 ascii, 0002 bigint, 0003 blob, 0004 boolean, 0005 counter, 0006 decimal, 0007 double, 0008 float, 0009 int, 000B timestamp,
000C uuid, 000D text (varchar), 000E varint, 000F timeuuid, 0010 inet, 0011 date, 0012 time, 0013 smallint, 0014 tinyint, 0020 list, 0021 map, 0022 set,
0030 UDT (keyspace, name, count, then name + type per field), 0031 tuple (count, types). 0000 is custom: a [string] with the class name, exactly:

```
org.apache.cassandra.db.marshal.DurationType
org.apache.cassandra.db.marshal.VectorType(org.apache.cassandra.db.marshal.FloatType , 3)          <- blank before the comma
org.apache.cassandra.db.marshal.VectorType(org.apache.cassandra.db.marshal.VectorType(org.apache.cassandra.db.marshal.FloatType , 2) , 2)
org.apache.cassandra.db.marshal.VectorType(org.apache.cassandra.db.marshal.FrozenType(org.apache.cassandra.db.marshal.ListType(org.apache.cassandra.db.marshal.Int32Type)) , 2)
org.apache.cassandra.db.marshal.VectorType(org.apache.cassandra.db.marshal.TupleType(org.apache.cassandra.db.marshal.Int32Type,org.apache.cassandra.db.marshal.UTF8Type) , 2)
org.apache.cassandra.db.marshal.VectorType(org.apache.cassandra.db.marshal.FrozenType(org.apache.cassandra.db.marshal.UserType(s0ts,61646472,737472656574:org.apache.cassandra.db.marshal.UTF8Type,7a6970:org.apache.cassandra.db.marshal.Int32Type,74616773:org.apache.cassandra.db.marshal.SetType(org.apache.cassandra.db.marshal.UTF8Type))) , 2)
org.apache.cassandra.db.marshal.LexicalUUIDType
org.apache.cassandra.db.marshal.CompositeType(org.apache.cassandra.db.marshal.Int32Type,org.apache.cassandra.db.marshal.UTF8Type)
org.apache.cassandra.db.marshal.DynamicCompositeType(a=>org.apache.cassandra.db.marshal.BytesType)
```

Element classes seen inside a vector: AsciiType, UTF8Type, ByteType (tinyint), ShortType (smallint), Int32Type, LongType, IntegerType (varint), FloatType,
DoubleType, DecimalType, BooleanType, UUIDType, TimeUUIDType, TimestampType, SimpleDateType, TimeType, InetAddressType, DurationType, BytesType, ListType, SetType, MapType,
TupleType, UserType, FrozenType. A UDT inside a class name has its type name and field names in hex (`61646472` = `addr`), its keyspace in plain text.
Inside a list, map, tuple or UDT a vector or duration is again a 0000 option at that place.

Value encoding that the spec does not say:
- **Vector elements have no length when the element is fixed-size**: boolean 1, int and float 4, bigint, double and timestamp 8, uuid and timeuuid 16, and a vector of those. **All others have an unsigned vint length first, tinyint, smallint, date and time included** (`vector<tinyint,2>` [1,-1] = `01 01 01 ff`).
- An empty value (0 bytes, not null) exists for int, bigint, varint, float, double, decimal, boolean, uuid, timeuuid, inet, timestamp, text, ascii and blob. The server refuses it for tinyint, smallint, date, time and duration. A plain empty collection is stored as null; a frozen one stays empty.
- A tuple may hold fewer parts than its type, and a UDT value written before `ALTER TYPE … ADD` has fewer fields. Missing parts are null.
- IPv4 written as `::ffff:1.2.3.4` is stored as 4 bytes.
- Binding a list with an empty int inside, though such a value can be stored, answers 0x0000 NullPointerException.

### 10.3 Page size

| 1M narrow rows, 89 MiB | First page | All rows | Biggest page |
|---|---|---|---|
| 1,000 | 6–47 ms | 7.4–8.4 s (23 s once, busy machine) | 91 KiB |
| 5,000 | 12–29 ms | 3.3–6.5 s | 454 KiB |
| 10,000 | 25–42 ms | 3.4–4.4 s | 908 KiB |
| **start 10, ×10, at most 5,000** | **2.5–4 ms** (23 ms cold) | 3.5–4.4 s | 454 KiB |

| Rows of 1 MB (400 on 5.0, 300 on 4.1) | First page | All rows | Client memory |
|---|---|---|---|
| 1 | 30–38 ms | 7.5 s / 5.2 s | +21 MiB |
| 10 | 134–243 ms | 5.4 s / 4.0 s | +159 / +120 MiB |
| 100 | 1.4 s / **49 s** (4.1: garbage collection without end) | 6.0 s / 55 s | +650 / +613 MiB |
| 200 | 3.4 s | 7.4 s | +787 MiB |
| 1,000 | **5.0 out of heap: 0x1300, heap dump written, `kill -9` tried on the server process** | – | – |
| start 10, aim 1 MiB a page | 110–140 ms | 6.9–7.2 s | +37–44 MiB |
| **start 10, aim 4 MiB a page** | 143–171 ms | 5.1–6.1 s | +26–62 MiB |

Rule to build (S4): `ask = min(next, rows still allowed + 1)`, `next = clamp(min(4 MiB / bytes per row of the last page, ask × 10), 1, 5000)`, first `next` = 10.
**Added in S10:** the last page says nothing of the next one. With 10,000 rows of 10 bytes in front of 200 rows of 1 MB, a page of 5,000 ended
in the server's read timeout after 33 s, and three such reads at once ran the 4.1 node (1 GB heap) out of memory. A page that ends in a read timeout
or a read failure is now asked for again with a fiftieth of its rows (10 at least), later pages stay at a fifth of the size that failed, and a
warning says so. A page is a read, and the paging state says where it goes on. A node that dies of the first such page is not helped by it.
The first page is the one risk that cannot be measured beforehand, so it must be small. The page buffer must be given back between pages (the spike rents it).
A 100-row "Select top" costs two requests this way: 10, then 90.

**Aggregates are the exception (S1).** The server computes one in pieces of the request's page size, all within one read timeout:

| `SELECT COUNT(*)` | 10 | 100 | 1,000 | 5,000 | no page size |
|---|---|---|---|---|---|
| 1M narrow rows, 5.0 | **0x1200 at 10 s** | **0x1200 at 10 s** | 2.7 s | 1.5 s | 1.4 s |
| 1M narrow rows, 4.1 | **0x1200 at 10 s** | 4.0 s | 2.0 s | 1.6 s | 53 s (once) |
| 1,000 rows of 1 MB, 5.0, 1 GB heap | 1.9 s | 1.3 s | **node out of memory, gone** | not reached | – |

**Decided 2026-12-23 (integrator):** no fixed size is right for both, so the size comes from the table. Before the first page of a SELECT whose select list
calls `count`, `sum`, `avg`, `min` or `max`, the client reads the table's `mean_partition_size` from `system.size_estimates` and asks for
`clamp(32 MiB / mean, 100, 5000)` rows; without an estimate, 100. A row is never larger than its partition, so such a page stays near 32 MiB. With every CPU busy (36 loops on 12 CPUs) even 5,000 ran into the limit, 8 times of 8 on each version, while 16 token ranges, one statement each,
worked 8 of 8: no integration test may count `rows_1m` in one statement and wait for the answer. Wide partitions of
narrow rows therefore get 100, and a large table of that shape times out; the message says that the server has one time limit for all the rows an aggregate reads. Built in S4.

### 10.4 Lexer facts, the same on 4.1 and 5.0

Same on 4.1 and 5.0. Evidence per line in `s0-tokenizer-probes.json`.
- Comments do not nest; a lone `\r` ends a line comment, U+2028 and U+0085 do not; `#` is no comment.
- Strings: no backslash escape; NUL is allowed in a string and nowhere else. `$$a$$$` is an error; `$$$a$$` is the text `$a`.
- Blanks are space, tab, `\n`, `\r`. Form feed, vertical tab, NBSP and a BOM are errors: **strip a BOM from an opened file**.
- Numbers: `1.` is valid; `.5`, `+1`, `1_000` are not. A minus sticks to the digits after it, so `2-1` and `id-1` are errors and `2 - 1` is fine. `-NaN` and `- Infinity` are fine.
- A uuid wins over a number, an exponent and a duration. `0xabc` is one token (odd length: refused later).
- Durations take any case, units y mo w d h m s ms us µs ns; `µ` is U+00B5 only, not U+03BC. `P1Y` is a duration, `p1y` a name.
- Bind markers: `?`, `:id`, `: id`, `:/**/id`, `:"Id"`, `:key`. Not markers: `:1`, `:select`, `$1`, `@id`. `{'k':now()}` has none. `{'k'::v}` and `{:k::v}` do parse as markers, but the server refuses them for a plain collection: "bind variables are not supported inside collection literals". UDT fields take them.
- `;` at the start is an error; `;;` at the end is fine; `;` right after `BEGIN BATCH` and `;;` inside a batch are errors. Two statements in one request are an error. `<>` is an error, `!=` parses. There is no `EXPLAIN`.
- 59 words cannot be bare names (same list for column, table, alias and keyspace, same on both versions): add allow alter and apply asc authorize batch begin by columnfamily create delete desc describe drop entries execute false from full grant if in index infinity insert into is keyspace limit materialized modify nan norecursive not null of on or order primary rename revoke schema select set table to token true truncate unlogged update use using view where with. **`false` and `true` are missing in the server's own reserved_keywords.txt.** Type names are stricter: 87 words (86 on 4.1, which allows `maxwritetime`).

### 10.5 Rights of a read-only role

A role with `SELECT` on one keyspace, and one with no grant at all, read the same system tables:

| Can read | Cannot read (0x2100) |
|---|---|
| `system.local`, `system.peers`, `system.peers_v2`, `system.size_estimates` | `system.built_views`, `system.compaction_history`, `system.prepared_statements` |
| all of `system_schema.*`, for **every** keyspace | `system_auth.roles` |
| `system_virtual_schema.*`, `system_traces.*` | `system_views.*` (4 tables tried), `system_distributed.view_build_status` |
| every `DESCRIBE`, `DESCRIBE CLUSTER` too; its own role in `LIST ROLES` | `LIST ALL PERMISSIONS` |

- So metadata needs no refusal; only `system_views` does. The explorer will show keyspaces the role cannot read. `USE` of one succeeds too.
- Unauthorized read: 0x2100 "User s0_ro has no SELECT permission on <table s0r1.t> or any of its parents". A table that does not exist is told as 0x2200 even without rights.
- With zero permission caches a `REVOKE` acts on the next statement of an open connection. A changed password does not end an open connection; a dropped role gives 0x2100 on its next statement. The default is 2,000 ms for all three caches.
- 5.0 and 4.1 refuse a second password change within 5 s of the first (0x1001 "Password for role … can only be changed every 5000ms."): **S1's start script must not CREATE ROLE and then ALTER its password.**

### 10.6 Fixture facts

- **yaml, the same keys on 4.1 and 5.0** (all off by default): `authenticator: PasswordAuthenticator`, `authorizer: CassandraAuthorizer`, `auto_snapshot: false`, `materialized_views_enabled: true`, `user_defined_functions_enabled: true`, `sasi_indexes_enabled: true`. 4.1 also has `scripted_user_defined_functions_enabled`; leave it false. `credentials_validity`, `permissions_validity`, `roles_validity`: the fixture has `200ms`, so a grant acts after at most 0.2 s. `0ms` reads the roles again for every statement of a batch (3.3 million reads while loading; 60 s instead of 42 s).
- **TLS:** `client_encryption_options: enabled: true, optional: false, keystore: <absolute path>, keystore_password, store_type: PKCS12, require_client_auth: false`. Replace that block only; `server_encryption_options` has keys of the same names. The image has keytool and python3 but **no openssl**; the spike's `docker/start.sh` makes a CA and a host certificate (SAN localhost, 127.0.0.1) with keytool and works on both images.
- **Default superuser** `cassandra` is created about 10 s after the port opens, so an open port does not mean sign-in works. Wait for "Created default superuser role" in the log, or better, for a sign-in. Drop it from the new admin's session (its own gives 0x2200 "Cannot DROP primary role for current login"); it does not come back after a restart (tried on 5.0).
- **Start in 8–11 s instead of 73–80 s**, through the environment variable `JVM_EXTRA_OPTS` (tried on both images):
  `-Dcassandra.superuser_setup_delay_ms=0 -Dcassandra.skip_wait_for_gossip_to_settle=0 -Dcassandra.ring_delay_ms=1000`. Only the three together were measured. Roles, schema and rows survive `docker restart` (back after 7 s, 5.0).
  One node only: do not use them for S8's cluster without a test, they shorten the waits nodes use to find each other.
- **Tables 25 times quicker** with `-Dcassandra.test.flush_local_schema_changes=false`: 0.02 s a table instead of 0.4–0.5 s.
  **Trap: after a `docker restart` everything was gone** (roles, keyspace, rows, and the default superuser with its known password was back). `nodetool flush` before the stop cures it (tried on 5.0).
  Recommended: leave it out of the fixture's normal start. If the 600-table bench needs it, seed with it, run `nodetool flush`, and only then write the ready marker.
- The heap is touched at start (`AlwaysPreTouch`), so memory is taken at once.
- On out-of-memory the server runs `kill -9` on itself, which does nothing for process 1 of a container: the node stayed up and still answered, with a heap dump of 625 MiB on its disk. Making the start script process 1 and letting it end with Java cures it (S1, tried on 5.0: exit 137, no heap dump).
- cqlsh's own driver (3.29.0) never verifies the server's certificate, whatever cqlshrc says; the fixture's `check.sh` does that with Python's `ssl`.
- `SELECT JSON` fails on a zero-length boolean on both versions (0x0000, NullPointerException); a plain `SELECT` reads the same row. Build no export or copy on it.
- `TCP_NODELAY` is needed: without it a request sent in two writes waits for the server's delayed ACK (the seed took 42 s, 13 s with it).
- SAI exists only on 5.0 (4.1: 0x2300 "Unable to find custom indexer class 'StorageAttachedIndex'"), vector too. SASI, old indexes and materialized views work on both. SASI gives a warning: "SASI indexes are experimental and are not recommended for production use."
- Seed: 1M narrow rows over 8 connections in unlogged batches of 100: 60 s on 4.1, 123 s on 5.0 (busy machine). Batches over 50 KiB are refused, over 5 KiB give a warning.

### 10.7 Error texts

| Case | Code and text |
|---|---|
| Wrong password or unknown user | 0x0100 "Provided username X and/or password are incorrect" |
| Role without LOGIN | 0x0100 "X is not permitted to log in" |
| Syntax | 0x2000 "line 1:0 no viable alternative at input 'SELEC' ([SELEC]...)" |
| Unknown keyspace, `USE` / `SELECT` | 0x2200 "Keyspace 'nope' does not exist" / "keyspace nope does not exist" |
| Unknown table | 0x2200 "table nope does not exist" |
| Already exists | 0x2400 |
| No rights | 0x2100 (§10.5) |
| Too few replicas | 0x1000 "Cannot achieve consistency level TWO", with required and alive |
| Read time limit | 0x1200 "Operation timed out - received only 0 responses." after 10 s; on 4.1 the same query ended with 0x1300 after 5 s |
| Read failure | 0x1300 "Operation failed - received 0 responses and 1 failures: UNKNOWN from …" |
| Function throws | 0x1400 "java.lang.ArithmeticException: / by zero", with keyspace, name and argument types |
| Statement id unknown | 0x2500 "Prepared query with ID … not found (…)". Nothing was run, so preparing again is no retry in the sense of D7 |
| Unreadable request | 0x000A "Unknown opcode 79", and the server then closes the connection |
| Server bug | 0x0000 with a Java exception name (missing SFUNC, empty int in a bound list) |
| Batch with conditions over several partitions | 0x2200 "Batch with conditions cannot span multiple partitions" |
| Unclosed batch | 0x2000 "… expecting K_APPLY" |

`USE` answers `Set_keyspace` with the exact-case name; dropping the current keyspace leaves the connection in it.
Nodes agree check: `SELECT schema_version FROM system.local` against `SELECT peer, schema_version FROM system.peers`.
A batch works as one QUERY text, with or without `;` between its statements, and may be empty.

### 10.8 Not answered

- Three nodes: answered by S8 (`CassandraClusterTests`): down replicas with needed and alive, a partly written unlogged batch, a silent replica, a schema change one node has not seen. A counter update at ALL can come back as done although one replica stayed silent (5.0.9, `cqlsh` too). Not tried: `LOCAL_QUORUM` over two datacenters.
- 4.0: not started. O2 lets it connect, CI does not cover it.
- All times come from a shared, busy machine. Measure §13's targets again on the S1 fixture.

## 11. Tests

**New**

| File | Proves |
|---|---|
| `Fakes/FakeCassandraServer.cs` | A v4 server without Docker that can stall, drop, lie and count writes |
| `CassandraFrameTests` | Split reads, wrong lengths, unknown opcodes, random bytes never hang or crash |
| `CassandraValueTests` | The type sheet: every type, null against empty, decimal scale 40, 8-element tuple, null in a tuple, nested UDT, vector, extreme dates |
| `CassandraFailureTests` | One case per row of §9 |
| `CassandraKeyspaceTests` | `USE` in one tab never moves another; a tab without a keyspace never inherits one |
| `CassandraRefusalTests` | Every refusal and its text |
| `CqlTokenizerTests`, `CqlClassifierTests`, `CqlCompletionTests`, `CqlCheckTests` | §6 |
| `Security/CassandraSecurityTests` | A peer the server advertises gets **zero** connections; TLS defaults and no downgrade; comment, `$$` and batch bypasses; redaction; hostile sizes and type depth |
| `Integration/Cassandra*Tests` | Runs, metadata, built-ins, tokenizer parity, tunnel, timings, on 5.0 and 4.1 |
| Vitest `cqlStatements`, `cqlParams`, `cqlFormat`, `ProfileEditor.cassandra`, `cassandraTree`, `ConsistencyChip` | §6, §7 |

**Existing suites.** Add a case to `CancelRecoveryTests`, `EngineRegistryTests`, `ConnectionStringPasteMatrixTests`,
`SecretRedactionTests`, `SecretAtRestMatrixTests`, `ProviderTlsHardeningTests`, `LexicalParityTests`, `IdentifierIdentityTests`,
`LiveCheckTests`, `ObjectIdSafetyTests` and the `Tier2*` suites. `git grep -il clickhouse -- sidecar/Querithm.Tests src scripts` lists most of them; suites that loop over every engine without naming one must be found by hand (S4).

**Two suites pick up a new engine by themselves and test it as TiDB:** `Tier2ColumnRowTests` and `Tier2ScopeTests` loop over
every engine, and their switches end in a default. Slice P makes them throw. S4 then leaves CQL out by name, with the
reason: they test joins and CTEs, which CQL lacks. When adding a case to any other suite, check its switch's default first.

**These assertions must change in S4:** `EngineRegistryTests` (`Assert.Empty(BehindFlag)`, "all exposed", the counts),
`CockroachDbTests` (last enum member), `engines.test.ts` (`hidden` is empty).

**UI smoke** (`smoke-ui.mjs --cassandra`): connect; a query with list, map, UDT, timeuuid and duration values; `USE`; Tx
and Plan greyed; a failed `IF`; Cancel a long read, then run again; the explorer's key labels; TRUNCATE on Production
shows the dialog and Cancel keeps the rows.

## 12. Slices

| Slice | Needs | Work | Done when |
|---|---|---|---|
| **P** prep, useful without Cassandra | – | D4 in the pool; unknown outcome for typed writes; Tx and Plan greyed by capability; the two default switches throw | Tests per engine, ClickHouse's Tx greyed, full gate |
| **S0** spike | – | §10 | Answers and numbers written into §10; O1 decided |
| **S1** fixture | S0 | `scripts/bench/docker/cassandra/`, compose, users, TLS, seed | Healthy; TLS and read-only sign-in shown by `cqlsh` |
| **S2** CQL core | S0 | Tokenizer, statement reader, splitter, classifier, redaction, `cassandra.json`, basic completion (no key roles) | Unit and bypass tests; parity list ready for S4 |
| **S3** protocol client | S0 | Frames, types, values, connection, command, reader, TLS, fake server | Frame, value, failure tests; fuzz run |
| **S4** engine lands hidden | P, S1, S2, S3 | Enums, `gen:contract`, language service, provider with basic metadata (keyspaces, tables, columns, primary key) and `DESCRIBE`, traits and every exhaustive table (about 40 compile-checked webview tables, the lexer's among them, need a plain `cql` row here; S6 refines them), the shared surround snippets hidden for CQL, consistency option, self-test, CI markers | Full gate; `cassandra ok` on all four RIDs; not in the picker |
| **S5** metadata | S4 | The other object kinds, change stamps, key role and store migration, explorer labels, Script as, "Count rows" refused, the INSERT and counter templates | `CassandraMetadataTests` on 4.1 and 5.0 |
| **S6** editor | S5 | Webview lexer, highlighting, tier 1, key-aware tier 2, checks, `USE` gaps, formatter, completion corpus | Vitest; metrics #4b, #5, #43, #44 |
| **S7** consistency and tracing | S4 | `ExecuteOptions`, chip, toggle, messages; "Copy as IN" and the Production dialog lines of §7 (no slice owned them before 2026-12-23) | UI and integration tests |
| **S8** SSH and cluster | S4 | Tunnel, three-node opt-in fixture, node loss, consistency errors | Tunnel tests on Windows, Linux, macOS; cluster suite |
| **S9** bench and smoke | S5, S6 | `run.mjs --cassandra`, `smoke-ui.mjs --cassandra`, CI steps | First measured §14 rows |
| **S10** release gate | all | `/qrm-security`, `/qrm-stress`, gate table in ARCHITECTURE | Every area Supported or Refused, with evidence |
| **S11** exposure | S10, O6 | Flag off, docs of §15 | CI release-smoke green on every RID |


**Do not add the enum values before S4.** `EngineRegistryTests` requires a provider for each, and CLAUDE.md §2 forbids stub engines. The
projects of S2 and S3 join `Querithm.Sidecar.slnx` and the test project; the Host references them from S4.

**Working with several agents.**
- Can run together: P with S0; then S1, S2 and S3; after S4, S5 with S7 and S8.
- S4 runs alone, since it touches every exhaustive table. S5 and S6 run in order: completion needs the key role.
- One integrator owns `CassandraProvider.cs`, `Core.cs`, `contract.ts`, `ARCHITECTURE.md` and `OPEN-ITEMS.md`; other agents hand over text for these.
- Give each agent its slice row, the sections it names, and §9. Each slice ends with the gate of CLAUDE.md §5 and `/review-fix`.

### State of the work

Updated after every merge into `dev`. A new session continues from here alone.

| Slice | State | Branch | Evidence |
|---|---|---|---|
| P | **Merged 2026-12-23** (`676c154`) | `cassandra/p` | On `dev` after the merge: 2,240 sidecar tests of the touched suites passed, 142 skipped (they need servers), 0 failed; Vitest `Bars`, `actions`, `commands` 525 passed; `tsc` clean. On the branch: `OutcomeUnknownIntegrationTests` 14 of 14 on seven real servers, pool cases on MySQL, MariaDB, TiDB, ClickHouse. SQL Server: CI only (OPEN-ITEMS). Full `pnpm test` runs at the end of the wave |
| S0 | **Done 2026-12-23** | `cassandra/s0-spike` (never merged, never pushed) | §10: 84 types and 227 values against `cqlsh` on 5.0, 196 on 4.1, none wrong; 1M rows page; Cancel returns in 0.3–5 ms |
| P follow-up | **Merged 2026-12-23** (`76e5577`) | `cassandra/p-fixes` | `BatchEffect` keeps one `Certain` flag that nothing sets again, so "rolled back by the server" is said only where the text settles it. On the branch: 4,674 tests of the touched suites passed, 4 skipped, 0 failed; `CutRunPropertyTests` 80,000 random scripts, 546,450 cuts, nothing wrong; `OutcomeUnknownIntegrationTests` 14 of 14 on MySQL, MariaDB, TiDB, CockroachDB, Oracle, PostgreSQL and ClickHouse (TiDB after a last fix). On `dev` after the merge: all sidecar tests, 12,408 passed, 0 failed, 712 skipped (they need servers). Two more reviews on `dev` found statements read as commits that are none (Oracle's private tables, MySQL's DROP PREPARE), all fixed; `OutcomeUnknownIntegrationTests` then passed on SQL Server too (a scratch container on port 14335) and again on MySQL, MariaDB, TiDB, CockroachDB and Oracle. Open: a MyISAM write is still told as rolled back (OPEN-ITEMS) |
| S1 | **Merged 2026-12-23** (`f82f1ac`) | `cassandra/s1-fixture` | `check.sh` in the containers: 26 of 26 on 5.0.9, 17 of 17 on 4.1.12, also after a restart under full CPU load; `FixtureSecretTests` 3, fixture Vitest 6 passed, no leak found by gitleaks. Three review rounds, and a fourth reader on `dev` for the last commit: nothing important. On `dev`: both nodes started, `check.sh` passed on both; on 4.1.12 a good seed stayed (ready in 12 s) and a table with a dropped column was named and loaded again |
| S2 | **Merged 2026-12-23** (`3a3edf2`) | `cassandra/s2-cql` | On the branch: 3,505 sidecar tests, 3,468 passed, 0 failed, 37 skipped (they need Docker or a switch); three review rounds, no way past the guard found. `CqlTokenizerTests` (177 texts that 4.1 and 5.0 answered), `CqlClassifierTests`, `CqlCompletionTests`, `CqlTimingTests`, `CassandraLanguageSecurityTests`, `SecretRedactionTests`. On `dev`: after S2 and S3 were merged, the touched suites together: 4,016 passed, 0 failed, 79 skipped (they need servers); `tsc` clean. The masking of typed secrets was then widened (comparisons, IN lists, signs, comments) and the masking in error texts rewritten for every engine: 807 passed, 0 failed, 10 skipped; 990,360 random cases equal to a brute-force reference |
| S3 | **Merged 2026-12-23** (`b5a3215`) | `cassandra/s3-protocol` | On the branch: `CassandraFrameTests`, `CassandraValueTests` (227 rows of the type sheet), `CassandraConnectionTests`, `CassandraFailureTests`, `CassandraSecurityTests` and the suites it touches: 1,167 passed, 72 skipped (they need servers), 0 failed; `CassandraClientTests` 13 of 13 on real 5.0.9 (TLS) and 4.1.12; `CassandraFuzzTests` 5,000,000 cases for each of four kinds, passed. Three review rounds. On `dev`: `CassandraClientTests` 13 of 13 against the S1 fixture; four more review rounds on the last commits, whose fixes (a Cancel after the answer to a lightweight transaction, `USE`, reply ids) pass: 2,249 tests of the touched suites passed, and the 2 that failed there were wrong expected texts in new S2 rows, since corrected |
| S4 | **Merged 2026-12-24** (`4951146`) | `cassandra/s4-engine` | On the branch: 4,830 sidecar tests of the touched suites passed, 0 failed, 166 skipped (they need servers); `CassandraIntegrationTests` and `CassandraClientTests` 38 of 38 on real 5.0.9 (TLS) and 4.1.12; Vitest `src` 11,782 passed, then the four folders of the last fix 8,079; `tsc` clean. Trimmed win-x64 publish: `cassandra ok`, exit 0; trim warnings 33 of 33. Published sidecar: linux-x64 +0.13 MiB, win-x64 +0.31 MiB (O5 allows 3). Not in the picker (`EngineRegistryTests`, `engines.test.ts`). Three review rounds: two important findings, both fixed (Run current statement sent one write out of a batch; an `AS$$` body was cut). On `dev` after the merge, the full gate: Vitest 12,068 passed; `dotnet test sidecar` 12,647 passed, 0 failed, 726 skipped (they need servers); `tsc` clean; completion baseline measured again, no accuracy lost |
| S5 | **Merged 2026-12-24** | `cassandra/s5-metadata` | A refresh sends 16 statements, each prepared first (about 32 requests), for 1 and for 600 tables of 15 columns (`CassandraMetadataTests`); it was not timed. On the branch: 2,219 sidecar tests of the touched suites passed, 0 failed, 67 skipped (integration, run on their own); `CassandraIntegrationTests` 25 and `CassandraMetadataIntegrationTests` 12 on real 5.0.9 and 4.1.12; Vitest: explorer, menus, engines and Expand * 489 passed, ER diagram 233 passed; `tsc` clean. Three review rounds; the last round's fixes were read by the integrator. The other nine engines' integration suites run in CI |
| S7 | **Merged 2026-12-24** | `cassandra/s7-consistency` | On the branch: 3,622 and 1,140 sidecar tests of the touched suites passed (a few are in both runs), 0 failed, 79 skipped (they need servers); `CassandraIntegrationTests` and `CassandraClientTests` 50 of 50 on real 5.0.9 and 4.1.12; Vitest 173 files, 4,477 passed; `tsc` clean. Three review rounds; the last round's fixes were read by the integrator. With it for every engine: the rows read before an error reach the grid (10 cases failed on the old loop). `PendingRowsIntegrationTests` for the server engines runs in CI first |
| S8 | **Merged 2026-12-24** | `cassandra/s8-ssh-cluster` | On the branch: 2,822 sidecar tests of the touched suites passed, 0 failed, 99 skipped (95 need Docker with their flag); 45 of 45 on real 5.0.9 (TLS) and 4.1.12 (plain), 7 of them through the real bastion; `CassandraClusterTests` 6 of 6 on three nodes, after one test's expectation was corrected (§10.8). Three review rounds; the last two commits (fixture and cluster suite only) were read by the integrator. Linux, macOS and the job `cassandra-cluster`: CI only |
| Small gaps of S1–S8 | **Merged 2026-12-24** | `cassandra/gaps` | What a check of the merged slices against this plan found missing (8 items). On dev: 2,243 sidecar tests of the touched suites passed on 5.0.9, 4.1.12 and through the bastion, 0 failed, 6 skipped (`CassandraClusterTests`); all 177 recorded texts of S0 give the recorded answers on both servers (`CqlProbesIntegrationTests`) |
| S6 | **Merged 2026-12-24** | `cassandra/s6-editor` | On the branch: 3,316 sidecar tests of the touched suites passed, 0 failed, 37 skipped (they need servers); `CassandraEditorIntegrationTests` 5 of 5 on real 5.0.9 and 4.1.12; Vitest 6,747 passed (the committed completion baseline is renewed on `dev`); `tsc` clean. Three review rounds. No completion number of the nine other engines moved, and tier 1 gives them the same lists as before |
| S9 | **Merged 2026-12-24** | `cassandra/s9-bench` | Every row of §13 but the installer sizes has a measured value, all inside their targets (three runs, quiet machine; `bench/results/2026-12-24-16-13-26-windows.json` and the two after it). UI smoke `--cassandra`: 0 errors on 5.0.9 (TLS) and 4.1.12 (plain), a step of CI's `integration-and-bench` too (not yet run there). The seeding start killed or stopped in five ways, and a table altered from outside: the next start was right each time. On dev after the merge: Vitest `scripts` 304 passed, `check.sh` right on both nodes, `CassandraClientTests` 15 of 15 (4.1 now warns on each CREATE TABLE: "Cluster already contains 670 tables"), the smoke with 0 errors again. Three review rounds: two important findings, both fixed |
| S10 | **Merged 2026-12-25** | `cassandra/s10-hardening` | Security: 19 findings (5 High, 7 Medium, 7 Low), 15 fixed, each with a test that failed before; the four open ones are Low and older than Cassandra ([report](../AuditReport/security-audit-2026-12-25-cassandra.md)). Stress: 37 stages with no error, every Cancel within 243 ms, five findings fixed, three of them for every engine ([report](../AuditReport/performance-stress-postmortem-2026-12-25-cassandra.md)). Every area is Supported or Refused with evidence (ARCHITECTURE "Cassandra release gate"), so O6 holds. Three review rounds each for the security fixes and the stress fixes. The full gate after the merge stands under **Next**. |
| S11 | **Merged 2026-12-25** (`8715625`) | `cassandra/s11-expose` | O6 holds: every area of the release gate is Supported or Refused with evidence, and CI's release-smoke passed on every system (run 51681059373). On the branch: Vitest 12,623 passed; 2,271 sidecar tests of the engine list, refusals and security passed, 4 skipped; UI smoke `--cassandra` on a default build with 0 errors on 5.0.9 (TLS) and 4.1.12 (plain). One review: no fault in the code; six sentences of the release note and the README that promised too much, corrected |

**Next:** nothing of this plan; what may follow is in §16 and OPEN-ITEMS. The full gate passed on 2026-12-25, before the last wording fixes in the tests of f42b563: 13,567 sidecar tests, 0 failed, 761 skipped (they need servers or a switch), and 12,628 Vitest tests; CI is green at 2b33177 ([51764765695](https://github.com/dev-taosif-net/querithm/actions/runs/51764765695)), and was at ed1c7f2 with the cluster ([51713054578](https://github.com/dev-taosif-net/querithm/actions/runs/51713054578)). Earlier: the full gate for S5, S7 and S8 passed on `dev` at eecc4fc: 12,856 sidecar tests, 0 failed, 754 skipped, and 12,184 Vitest tests; for S6 at 8b4f268 (2026-12-24): 13,271 sidecar tests, 759 skipped, 12,558 Vitest tests and `tsc`, with one failure, a limit in seconds that Vitest beside it broke (`TSqlReferenceScaleTests`, since then a comparison of two sizes). CI has `--profile cassandra` and `check.sh`, so `dev` may be pushed.

How it is run: one integrator plus up to four slice agents, each on its own branch and worktree. Slices run only the
suites they touch; the full `pnpm test` runs on `dev` after each wave (owner's instruction for this phase).

## 13. Performance targets

Targets copied from the existing metrics. Measured by S9 on 2026-12-24 (ARCHITECTURE §14 has the method): 3 = 46–50 ms, 15 = 1.3–2.0 ms, 9 = 287–306 ms, 9b = 144–146 ms, 11cold = 65–69 ms, 5 = 15.7–15.9 ms; #4b, #4f, #4h, #5h, #43 and #44 by S6. The sizes come from CI run 51628230171: Cassandra adds 0.20 MiB to the published sidecar on linux-x64, osx-x64 and osx-arm64 and 0.51 MiB on win-x64 (O5 allows 3). S9 added `3tls`, `11lat`, `9lat` and `9lat15`.

| Id | Measured as | Target |
|---|---|---|
| 3.cassandra | `query.execute` → first batch on a stored 1M-row table; also record the whole read | ≤ 1 s |
| 15.cassandra | `query.cancel` 200 ms into a full read → `query.done`; also record when the server stops | ≤ 500 ms |
| 9.cassandra | Full refresh of 600 tables × 15 columns | ≤ 3 s |
| 9b.cassandra | Refresh after one `ALTER TABLE` | ≤ 2 s |
| 11cold.cassandra | A new session's first statement on a cold connection | ≤ 300 ms |
| 5.cassandra | Tier-2 completion on the 600-table schema | p95 ≤ 150 ms |
| #4b, #4f, #4h, #5h, #43, #44 | Add Cassandra to the existing loops | Unchanged |
| 17, 17.appimage | Installer sizes | ≤ 120 MiB, ≤ 150 MiB |

## 14. Fixture, CI and packaging

- **Image.** `cassandra:5.0.9` and `cassandra:4.1.12`, pinned by digest, since tags are rebuilt. Not `latest`.
- **Ports.** 19042 (5.0, TLS only), 19043 (4.1, plain), 19044–19046 (the three nodes of the cluster, `cassandra-n1` to `-n3`).
- **Setup.** The official image has no init folder and no sign-in variable, so the fixture needs its own `start.sh` (as `tidb/start.sh`): make a certificate, patch `cassandra.yaml` (password sign-in, authorizer, TLS, materialized views and functions on, `auto_snapshot: false`), start, create an admin and a read-only role, drop the default superuser, write a ready marker.
- **Memory.** Start with a 1 GB heap and a 2 GB limit per node; measure in S0.
- **Seed.** Cassandra has no `numbers()`: load a 1M-row table once, guarded by a marker.
- **CI.** Add the profile to `integration-and-bench` if both nodes fit in 4 GB and 6 extra minutes (the job took 46.5 of its 120 minutes in CI run 50983776051). Otherwise a job of its own. The cluster runs only on request, like `tidb-cluster`. **Decided 2026-12-25: a job of its own, `integration-cassandra`.** In CI run 51628230171 the profile added about 12 minutes to `integration-and-bench`, and with ten servers on one runner the 4.1 node answered nothing for 131 s, which failed four tests. The two jobs' test filters are each other's opposite, so every test runs in exactly one of them. Add `cassandra ok` to the marker loops in **both** `ci.yml` and `release.yml`.
- **Secrets.** The fixture password goes through `fixture-secrets.mjs`, `FixtureSecrets` and `.gitleaks.toml`.
- **Fallback only.** Package pins, a §2 row, notices, trim roots, `trim-warnings-baseline.json`, and the NuGet, licence and vulnerability checks.

## 15. Docs to change

| Slice | Docs |
|---|---|
| P | ARCHITECTURE §6 (pool), §7 (unknown outcome); OPEN-ITEMS entries it closes |
| S4 | ARCHITECTURE §2, §3, §5 (types), §6, §7, §13 (D2 as a rule), §16 (own client, refusals, no cancel) |
| S5–S8 | ARCHITECTURE §8, §9, §10, §12, §13.4 |
| S9 | ARCHITECTURE §14 rows |
| S10 | ARCHITECTURE "Cassandra release gate", in the shape of TiDB's |
| S11 | CLAUDE.md §2 engine list, README, the descriptions in `package.json`, `Cargo.toml` and `tauri.conf.json`, the engine lists in `.claude/skills` and `.github/ISSUE_TEMPLATE/bug_report.yml`, OPEN-ITEMS (one entry per refused feature), the release note, and this plan's row removed from [README](README.md) |

Release note, first draft: "**Cassandra:** connect over TLS, browse your keyspaces and run CQL. Editing rows and importing
files are not available yet; Querithm tells you why."

## 16. After the first version, in this order

1. **Find usages:** views, aggregate functions and types; one-line renames of key columns and type fields.
2. **Import:** warn that existing keys are overwritten, leave out counter tables, leave empty cells unset (a null writes a tombstone), report what was written when it stops part-way.
3. **Activity monitor:** one node's clients, thread pools and running queries from `system_views`, labelled as one node, with no kill.
4. **Grid edit:** `IF` conditions on the old values, one partition per Apply, in a path of its own. `DataEditorService` relies on BEGIN, affected-row counts and ROLLBACK, and Cassandra has none of them.
5. **Schema compare**, view only.
6. **Data compare**, last: the merge expects key order and Cassandra returns token order.
7. **Other products and failover:** each needs a fixture or a test account first.

## 17. Risks

| Risk | Answer |
|---|---|
| Our protocol client has a decoding bug and shows a wrong value | Type sheet against `cqlsh` on two versions; fuzz test; a value we cannot read ends the result with an error that names its column (as §5.4 asks), never a guess |
| The client costs more than expected | S0's time box and gate; the fallback keeps every other slice |
| Users expect joins, transactions and plans | Every refusal says why and what to do instead |
| Cassandra 6 ships first | Re-check protocol v4, `BEGIN TRANSACTION` and the 4.0 floor at S1 |
| One-node connections surprise cluster users | Said in the dialog and in the lost-connection error |
| CI time and memory | Measured in S0; own job if over the limit |

## 18. Sources

Read 2026-12-22; check again before use.

- Versions: [cassandra.apache.org download page](https://cassandra.apache.org/_/download.html) (5.0.9, 4.1.12, 4.0.21; 6.0 is an alpha)
- Protocol: [native_protocol_v4.spec](https://github.com/apache/cassandra/blob/cassandra-5.0.9/doc/native_protocol_v4.spec)
- Grammar: `src/antlr/Lexer.g` and `Parser.g` in [apache/cassandra](https://github.com/apache/cassandra/tree/cassandra-5.0.9/src/antlr)
- Server defaults: [cassandra.yaml](https://github.com/apache/cassandra/blob/cassandra-5.0.9/conf/cassandra.yaml)
- Driver: [CassandraCSharpDriver 3.23.0](https://www.nuget.org/packages/CassandraCSharpDriver/3.23.0) and its [source](https://github.com/datastax/csharp-driver/tree/3.23.0/src/Cassandra). It is moving to the Apache project ([board minutes](https://www.apache.org/foundation/board/minutes/Cassandra.html)), so the package name may change
- Virtual tables: [Cassandra docs](https://cassandra.apache.org/doc/latest/cassandra/managing/operating/virtualtables.html)
- Trademark: [Apache marks policy](https://www.apache.org/foundation/marks/)
