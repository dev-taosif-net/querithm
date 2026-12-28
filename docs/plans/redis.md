# Redis and Valkey support (Phase D9)

Status: **planned, nothing built.** Written 2026-12-28 from the code at `9c5e40e5`, the Cassandra plan and the pages in §16.

Goal: Redis as the eleventh engine, and the first one without SQL. A user connects over TLS, browses keys by prefix and type,
opens a key in the grid, and runs Redis commands with completion, Cancel and Production guards. What Querithm cannot do safely
is refused with a reason.

**No server was run for this plan.** Repo facts were read in the code. A line marked **[S0]** is an assumption that session 1 must
confirm or correct before anything is built on it.

## 1. How to work with this plan

One session does one row of §11, in order. Each session starts with this prompt (change the number):

> Read CLAUDE.md, docs/plans/redis.md and the Redis entries of docs/OPEN-ITEMS.md. Do session **N** of §11 and nothing after it.

Every session:

1. **Starts** by reading §3 (decisions), §4 (design), its own row and block in §11, and the state table at the end of §11.
2. **Works** on its own branch `redis/sN-name` from `dev`, in vertical slices (CLAUDE.md §5), tests with the code.
3. **Ends** with the gate of CLAUDE.md §5, `/review-fix`, the docs of §13, open work written to [OPEN-ITEMS](../OPEN-ITEMS.md), and
   its row in the state table filled in: branch, date, what ran, what was not run and why. The next session continues from that table alone.
4. **Merges** into `dev` only when the owner says so. The engine stays hidden behind `dev.engines` until session 14.

If a session is too large, split it at a point where the tests pass, and write into the state table where it stopped.

**A started spike exists.** The worktree `.claude/worktrees/redis-s0` (branch `redis/s0-spike`) has an untracked folder `spike/redis-s0`:
a small RESP3 client, 14 test modes and a script for three servers. Its answers were not found in the repo. It is not
committed, so removing that worktree loses it. Session 1 starts from it.

## 2. What the first version does

| Area | First version | What the user reads where it is refused |
|---|---|---|
| Servers | Redis 6.2 and later, Valkey 8 and later (R2) | "Querithm needs Redis 6.2 or later. This server is {version}." |
| Connect | One server; password, user name and password (ACL), or none; TLS; SSH tunnel | See §7 |
| Run commands | One command per line, `MULTI … EXEC`, Lua with `EVAL`, row limit, Cancel | – |
| Results | Every RESP3 reply type in the grid; binary values kept exactly | – |
| Key browser | Pages of keys with type and expiry; filter by pattern and type; folders by prefix | – |
| Open a key | String, hash, list, set, sorted set, stream, JSON: the first part, then more on request | "Querithm cannot show a key of type {type} yet. Run its module's commands in a tab." |
| Completion, help | Commands, subcommands, arguments, key names seen in the browser | – |
| Transactions (Tx button) | Refused | "Redis has no transactions that can be rolled back. Write MULTI … EXEC in one run to send commands together." |
| Subscribe, MONITOR | Refused | "{command} turns the connection into a stream of messages, which a query tab cannot show yet." |
| Query plan | Refused | "Redis has no query plan." |
| Grid edit | Refused | "Editing values in the grid is not available for Redis yet. Run SET, HSET or another command in the tab." |
| Import | Refused | "Import into Redis is not available yet: a key that exists would be replaced without a warning." |
| Schema and data compare, find usages, rename, ER diagram | Refused | "Redis keys have no schema, so there is nothing to compare." (and the like, one text each) |
| Activity monitor | Refused at first, first follow-up (§14) | "The activity monitor is not available for Redis yet." |
| Cluster | One node of it; other nodes are not followed (R6) | "This key is on another node ({address}). Connect to that node to read it." |
| Sentinel | Refused | "This is a Sentinel, not a data server. Enter the address of the Redis server itself." |

Not claimed, since no fixture proves them: Redis Cloud and Redis Software, ElastiCache, MemoryDB, Azure Managed Redis, Memorystore,
KeyDB, Dragonfly, Garnet. If one is recognised, the connection opens with a notice that Querithm is not tested with it.

Refusing grid edit and import follows the owner's decision of 2026-12-26 that features which write data stay out for the newest engines.

## 3. Owner decisions

Answer before the session in the last column. Until then the recommendation is only a proposal.

| # | Question | Recommended | Why | Needed before |
|---|---|---|---|---|
| R1 | Own RESP3 client, or StackExchange.Redis 3.6.0 (MIT)? | Own client, if S0 passes its gate (D1) | One connection per borrow, Cancel, `SELECT`, streaming large replies and limits on hostile replies all need the socket | S3 |
| R2 | Lowest versions | Redis 6.2, Valkey 8 | `HELLO` came with 6.0, `RESET` and `CLIENT INFO` are in the 6.2 line; below that a second protocol path is needed | S1 |
| R3 | Is `DEL` / `UNLINK` confirmed as destructive? | Only with more than one key, or on Production | One named key is like a `DELETE` with a key. Asking on each one teaches people to click through | S2 |
| R4 | Does a script stop at the first error? | Yes | As Cassandra; later commands may depend on it. `redis-cli` goes on, so say it in Messages | S4 |
| R5 | Default TLS mode | Verify full, as every engine (§13 rule 2) | Many local servers are plain, so the error text must name *Disable* and say what it gives up | S4 |
| R6 | Follow a cluster's other nodes? | No in the first version | It means dialling addresses a server sends, which D2 forbids. It needs its own rule and tests | S4 |
| R7 | Key names over JSON-RPC, or Arrow? | JSON-RPC, at most 1,000 a page (D7) | They fill a tree, like table names. Values always go as Arrow. Needs a §16 entry | S5 |
| R8 | Name in the UI | "Redis / Valkey", like "MySQL / MariaDB", with our own mark | Redis's policy allows truthful naming; it does not say a third party may use the logo | S4 |
| R9 | Expose the engine | After S10, if every area is Supported or Refused with evidence | Same process as the last four engines | S11 |

## 4. Design decisions

**D1. Querithm speaks RESP3 itself.** One `RedisConnection : DbConnection` is one TCP socket with one command, or one `MULTI` block,
in flight. The Cassandra provider is the pattern.

| | Own client (recommended) | StackExchange.Redis 3.6.0 (fallback) |
|---|---|---|
| Fit with Core's pool | One pooled connection = one socket | One shared connection for all callers; a second pool under ours |
| `SELECT`, `WATCH` | Belong to the connection | Must be kept apart per tab by hand |
| Blocking commands | Any | Its docs: they never run on the shared connection; a small set of leased ones, marked experimental |
| Large replies | Items go to Arrow as they arrive | Not checked: whether it can hand over a reply item by item **[S0 only if the gate fails]** |
| Cancel | We close the socket | Not checked |
| New dependencies | None | The package, RESPite, System.IO.Hashing; trimming to be proven |
| Cost | We own a parser of untrusted bytes | Less code, more workarounds |

*Gate for our client:* in S0 every reply equals what `redis-cli` prints on all three servers, TLS and sign-in work, one million items
stream with bounded memory, and Cancel ends a stuck read. If a point fails, stop and ask the owner.

**D2. Querithm connects and signs in only to the endpoint the profile names.** `MOVED`, `ASK`, `CLUSTER SLOTS`, `ROLE` and
Sentinel replies are data and are never dialled. This extends the existing Cassandra rule in §13, with a test.

**D3. One line is one command.** The rules are `redis-cli`'s, with three additions:

| Rule | Behaviour |
|---|---|
| Separator | The end of the line. `;` is an ordinary character; a line ending in `;` gets a live warning |
| Quotes | `"…"` knows `\n \r \t \b \a \\ \" \xHH`; `'…'` knows only `\'`. A closing quote must be followed by a blank |
| Added: several lines | A quoted argument may go over line ends, so a Lua script stays readable. The line end is sent as `\n` |
| Added: comments | A line whose first character is `#` is a comment and is never sent. No Redis command starts with `#` |
| Added: nothing half-sent | An open quote anywhere refuses the whole script before the first command: "A quote is not closed, so nothing was sent." |

Reading is by a tokenizer over the text, never regex. The sidecar and the webview each have one, held to one shared list of cases.

**D4. `MULTI … EXEC` is one unit.** The splitter returns the block as one batch, and the client writes it in one go. A `MULTI`
without `EXEC` or `DISCARD` is refused: "This MULTI has no EXEC, so nothing was sent." `WATCH` works inside one run; the connection is
closed after it, so nothing leaks to another tab. After `EXEC`, each command is one result row (command, reply, error), and a failed one
adds: "{n} of {m} commands failed. Redis does not roll back, so the others took effect."

**D5. A database is a number.** Names are `db0` to `db15` (or what `CONFIG GET databases` says). Managed servers often refuse `CONFIG`, so
the list then falls back to `INFO keyspace` plus `db0` plus the profile's own. `SELECT n` in a script works and moves the tab.
A script or a transaction can change the database without a visible `SELECT` **[S0]**, so after `EVAL`, `FCALL` and `EXEC` the client asks
`CLIENT INFO`. If it cannot know the database, it drops the connection: the next command must never run in the wrong one. A tab with no
database chosen is in `db0` and never inherits another (ARCHITECTURE §6 rule 2).

**D6. No retry, ever.** `INCR` or `LPUSH` could apply twice. A write that was sent and not answered is told as "may or may not have
been applied".

**D7. Keys are not metadata.** A server can hold hundreds of millions, and key names are user data (often user ids or e-mail addresses).
- Keys never enter `store.db`, the metadata snapshot, logs or crash dumps. They live in memory for the open browser only.
- The browser reads pages with `SCAN`, never `KEYS`. A page ends at 1,000 keys or 300 ms of looking, whichever is first, and says how many
  keys were looked at. `SCAN` may return a key twice (documented), so pages are de-duplicated.
- `SCAN` without a `TYPE` filter plus one pipelined `TYPE` and `PTTL` per key. No `MEMORY USAGE` and no size until a key is opened.
- Browsing must not change which keys the server evicts: `CLIENT NO-TOUCH ON` on the browser's connection where it exists (7.2+) **[S0]**.
- Key names are bytes. One that is not UTF-8 is shown in `redis-cli` notation (`\xff`), and its exact bytes travel beside it.

**D8. Opening a key runs a visible command.** It opens a tab with a bounded read, like "Select top", through `query.execute`, so
values reach the grid as Arrow and the guard, history and Cancel work as always:

| Type | Command |
|---|---|
| string | `GET k`, or `GETRANGE k 0 1048575` over 1 MB, with a note |
| hash, set | `HSCAN k 0 COUNT 100`, `SSCAN k 0 COUNT 100` |
| list, sorted set | `LRANGE k 0 99`, `ZRANGE k 0 99 WITHSCORES` |
| stream | `XREVRANGE k + - COUNT 100` |
| JSON (`ReJSON-RL`) | `JSON.GET k`, opened in the JSON viewer |

"Delete", "Rename" and "Set expiry" write the command into a tab and do not run it.

**D9. Command knowledge is a table, not a guess.** Name, arguments, flags, key positions, categories and one line of help for each
command are generated from Valkey's JSON files (BSD-3-Clause; add it to the notices). Redis 8's own files are under RSALv2, SSPLv1 or
AGPLv3, so they are **not** bundled. What only the server knows (modules such as `JSON.*` and `FT.*`, newer commands) is read with
`COMMAND DOCS` (7.0+) and `COMMAND INFO` at the first need and kept in memory. Server text is untrusted: bounded and shown as plain text.
The **guard uses only the bundled table and our own list**, never what a server says of itself.

**D10. A command dialect is not a SQL dialect.** `Engine.Redis`, `Dialect.Redis`, and a new webview trait `commandLines: true`. Where it
is set, the SQL parts are off: tier-1 scanner, snippets, name checks, Expand \*, Format, pair marks, ER diagram, Tables and Views
folders. They must be off by trait, not by about 40 `if redis` tests.

## 5. Replies in the grid

An Arrow column has one type, sent before its rows. Redis lists mix types, so value columns use the existing per-cell storage class
(`ColumnHint.Dynamic`, made for SQLite): text, integer, real, binary or null for each cell.

| Reply | Grid |
|---|---|
| One value (`+ $ : , # ( =`), null | One row, column `value` |
| Array, set | One row per item: `#`, `value` |
| Map (`HGETALL`, `CONFIG GET`) | `field`, `value` |
| Pairs with a score (`ZRANGE … WITHSCORES`) | `member`, `score` |
| Stream entries (`XRANGE`, `XREAD`) | `stream` where there are several, `id`, `fields` |
| `SCAN` family | The items as rows; the next cursor in Messages, with the command that goes on |
| `INFO`, `CLIENT LIST` | `section`, `name`, `value`; one row per client |
| Anything nested deeper | One cell in `redis-cli` notation, opened in the cell viewer |
| Error | Messages, with the server's text |
| Push, attributes | Read and dropped; never shown as a row |

- A bulk string that is valid UTF-8 is text, otherwise binary. The user's text is never changed, and no value is guessed to be a number.
- Which command gets which shape is a table in the provider. An unknown command falls back to the reply's own form.
- Items go to Arrow as they arrive. The server sends the whole reply whatever our row limit is, so past the limit the client either
  reads and drops the rest or closes the connection. Which is cheaper at what size: **[S0]**, question 3.
- One value may be 512 MB (the server's default limit). The grid's own cut applies (1 MB of text, 64 KB of binary in a cell). How much of the rest
  is kept for the cell viewer is decided in S3 with a number and a test.

## 6. Sidecar

### 6.1 New projects

| `Querithm.Providers.Redis/` | Holds |
|---|---|
| `RespReader.cs`, `RespWriter.cs`, `RedisLimits.cs` | The protocol, with limits on line, bulk, count and depth |
| `RedisConnection.cs`, `RedisCommand.cs`, `RedisDataReader.cs` | The ADO.NET classes Core needs |
| `RedisShapes.cs` | §5: reply to columns |
| `RedisConnections.cs`, `RedisTls.cs`, `RedisErrors.cs`, `RedisProduct.cs` | Profile, URIs, TLS, error texts, product detection |
| `RedisKeys.cs` | The key browser's reads |
| `RedisProvider.cs`, `RedisUnavailable.cs`, `RedisSelfTest.cs` | `IDbProvider`, refusals in one place, `redis ok` in the trimmed build |

`Querithm.Intelligence.Redis/`: `RedisTokenizer`, `RedisScript` (splitter), `RedisCommands` (the table), `RedisGuard`, `RedisRedaction`,
`RedisCompletion`, `RedisChecks`, `RedisLanguageService`.

### 6.2 `IDbProvider` answers that differ from Cassandra's

| Member | Answer |
|---|---|
| `Traits` | Port 6379; auth `Password` and `None`; `NameMatch` ordinal; `AnswerSettlesStatement` true |
| `OpenAsync` | Connect, TLS, then `HELLO 3 [AUTH user password] SETNAME querithm` and `SELECT n` in one write. `HELLO`'s `mode` finds Sentinel and cluster |
| `ValidateAsync` | `PING` |
| `LeavesOnSession` / `ResetAsync` | `None` for all allowed commands but `WATCH`, `CLIENT …` settings and `READONLY`: those are `Kept`, and the connection is closed instead of reset (`RESET` drops sign-in, database and RESP3) |
| `CloseAbortsCommand` | true |
| `Metadata` | An empty snapshot. Functions (`FUNCTION LIST`) may come later |
| `ParseConnectionString` | `redis://` and `rediss://` URIs, and StackExchange.Redis's `host:port,password=…,ssl=true`. `redis://` turns TLS off by name, so the note says so. Affinity only for these two forms |
| `OutcomeKnown` | True for any error reply, and for a command that was never sent |

### 6.3 Commands with their own rule

| Commands | Rule |
|---|---|
| `SUBSCRIBE` family, `MONITOR` | Refused (§2) |
| `AUTH`, `HELLO`, `RESET`, `QUIT`, `CLIENT REPLY`, `CLIENT TRACKING`, `SYNC`, `PSYNC`, `REPLCONF`, `ASKING` | Refused: they change or end the connection Querithm manages. `AUTH` says "Use another connection profile to sign in as a different user." |
| `BLPOP`, `XREAD BLOCK`, `WAIT` and the like | Allowed; they wait until an answer, the command timeout or Cancel |
| `EVAL`, `FCALL` | Allowed; the text cannot show what they write, so Production asks. `EVAL_RO` and `FCALL_RO` count as reads, since the server enforces it |

### 6.4 Guard

| Class | Commands |
|---|---|
| Destructive | `FLUSHALL`, `FLUSHDB`, `SWAPDB`, `SHUTDOWN`, `DEBUG`, `MIGRATE`, `RESTORE … REPLACE`, `CONFIG SET / REWRITE`, `SCRIPT FLUSH`, `FUNCTION FLUSH / DELETE / RESTORE`, `ACL SETUSER / DELUSER / LOAD`, `REPLICAOF`, `FAILOVER`, `CLUSTER` changes, `MODULE LOAD / UNLOAD`, `CLIENT KILL / PAUSE`, `DEL` and `UNLINK` by R3 |
| Blocks the server (asks on Production) | `KEYS`, and a full `SMEMBERS`, `HGETALL`, `LRANGE 0 -1`, `SORT` only as a live hint, since the text does not show the size |
| Write | The table's `WRITE` flag |
| Read | The table's `READONLY` flag |
| Unknown name (module, renamed command) | Not parsed, so Production asks |

Each command inside a `MULTI` block is classified alone. `ReadEffect` follows the same table. `confirmedDestructive` stays enforced
in the sidecar (§13 rule 7).

### 6.5 New contract

`keys.scan` (session, database, cursor, pattern, type, limit) and `keys.info` (one key: type, expiry, length, memory, encoding), both
with a `cancelId` as `meta.script` has. Bounds at the RPC: pattern ≤ 1,024 characters, limit 1 to 1,000, cursor an unsigned 64-bit number,
key ≤ 64 KB. A page of names is cut at 4 MB. Then `pnpm gen:contract`.

## 7. Connection and security (§13)

- **TLS.** The modes and the shared check of Cassandra (`ServerCertificate`): Verify full by default, Verify CA, Require (warned),
  Disable (warned). "Prefer" is refused. Never fall back to plain text. What a server does with the wrong kind of greeting: **[S0]**, question 6.
- **Password.** Sent only after TLS is settled and only to the profile's endpoint. Blank user name means the `default` user. A server that
  needs none and gets one, or the reverse, has its own text.
- **Hostile replies.** Limits on line length, item count, depth, total bytes and error text, each with a test. A length from the server never
  sizes a buffer.
- **Redaction before history:** `AUTH`, `HELLO … AUTH`, `ACL SETUSER` (`>pw`, `<pw`, `#hash`), `CONFIG SET` of `requirepass`, `masterauth`,
  `tls-key-file-pass` and the like, `MIGRATE … AUTH / AUTH2`. Refused commands are redacted too, since their text may still be kept.
- **Logs.** No command text, key name or value.
- **Injection.** The browser sends keys and patterns as RESP arguments, never as text. A command written into a tab goes through one
  quoting function with a round-trip test: any bytes in, the same bytes sent.
- **SSH.** One socket per open and none to cancel, as Cassandra, so the forward works on macOS too.
- **Not in the first version:** client certificates, Entra or IAM tokens, Unix sockets. Each is refused with its reason.

## 8. When things fail

| Failure | The user reads | Connection |
|---|---|---|
| Server down at open | Host and port could not be reached | – |
| Plain server, TLS expected | "This server did not answer with TLS. If it has none, choose Disable: your password and data then travel unencrypted." | – |
| Wrong password (`WRONGPASS`), sign-in needed (`NOAUTH`) | Sign-in failed, with which of the two | Dropped |
| `NOPERM` | The server's text: the command or key the user may not use | Kept |
| Connection lost, read | The rows so far, and that the rest was not read | Dropped |
| Connection lost after a write was sent | "The command may or may not have been applied. Check before running it again." | Dropped |
| Connection lost during a `MULTI` block | The same: the server may have received `EXEC` | Dropped |
| Cancel, command timeout | "Stopped waiting. Redis has no cancel, so the server may still finish this command." | Dropped |
| Cancel of `BLPOP` and the like | Whether an element can be lost: **[S0]**, question 5. The text follows the answer | Dropped |
| `BUSY` (a script runs) | "A script is blocking this server. SCRIPT KILL stops it if it has written nothing." Never sent by Querithm itself | Kept |
| `LOADING`, `MISCONF`, `OOM`, `READONLY`, `CLUSTERDOWN` | The server's text and one sentence on what to do | Kept |
| `MOVED`, `ASK`, `CROSSSLOT` | §2, with the address as text | Kept |
| Reply Querithm cannot read | The server sent a reply Querithm cannot read | Dropped |
| Key gone or changed type between browsing and opening | "This key no longer exists" / the new type, and the row is refreshed | Kept |
| SSH tunnel lost, sidecar restart | As every engine | Dropped |

Every row gets a test with a fake server, which also proves that each write arrives **exactly once**.

## 9. Webview

- **Connection dialog.** Host, port 6379, user name (optional), password, database number, TLS. Pasting a `redis://` URI fills it.
- **Explorer.** Under a server: `db0 · 1,204 keys` (from `INFO keyspace`), then **Keys** (opens the browser). No Tables or Views folders.
- **Key browser.** A pane with a pattern box, a type filter, a virtual list and "Load more". Folders come from the `:` in the names seen so
  far, so a folder says "120 loaded", never a total. Every row has a type label in words, not only a colour. Full keyboard use; states for
  empty, loading, "looked at 500,000 keys, 3 match so far", error and disconnected.
- **Row menu.** Open, Copy name, Copy as argument, Write DEL / RENAME / EXPIRE command, Refresh.
- **Editor.** Own Monaco language `redis`; completion from the command table; argument help while typing; `Ctrl+/` writes `#`; Run runs the
  line, the selection or the `MULTI` block at the caret.
- **Toolbar.** Tx and Plan greyed with the sidecar's reason; Format hidden or greyed by the trait.
- **Production dialog.** `FLUSHALL`: "Removes every key in every database of this server." `KEYS`: "Blocks the server for other clients until it has
  looked at every key."
- **Mark.** Our own shape and colour, checked by `engineMarkColors.test.ts`, not Redis's logo. The attribution line that the policy asks for goes to
  the notices and the About text.

Compile-checked tables fail by themselves. These do not and must be read by hand: every `Partial<Record<Engine|Dialect, …>>` and every
`dialect ===` or `engine ===` test (`git grep` for both).

## 10. Spike questions (S0)

Fill in the answers here, for each of the three servers. The number is the mode's question in `spike/redis-s0/Program.cs`.

| # | Mode | Question | Answer |
|---|---|---|---|
| 1 | `types` | Do our decoded replies equal what `redis-cli -3` prints, nested, binary and error replies included? | |
| 2 | `signin` | Sign-in, name and `SELECT` in one write; ACL user; wrong password; none needed; TLS checks; time per open | |
| 3 | `load`, `big` | One million items: first 1,000 and all, peak memory; dropping the rest against a new connection | |
| 4 | `cancel` | Does closing the socket end our wait? What do `KEYS`, `BLPOP` and an endless script do on the server afterwards? | |
| 5 | `lose`, `stall` | Can a cancelled `BLPOP` lose an element? Is `CLIENT UNBLOCK` safer? The code notes that this check hung twice on Redis 8 over TLS: find out why | |
| 6 | `wrongport` | Plain greeting to a TLS port and the reverse: what comes back, and how soon? | |
| 7 | `select` | Which of `EXEC`, `EVAL`, `FCALL` move the connection to another database? What may a script not call? | |
| 8 | `touch` | Which reads mark a key as used, and does `CLIENT NO-TOUCH` stop that? | |
| 9 | `scan` | `SCAN` at `COUNT` 10 to 100,000 on 10M keys: keys per second, and what another client's `PING` waits | |
| 10 | `quotes` | Do 3,000 lines split into the same arguments as in `redis-cli`? | |
| 11 | `role` | What may a read-only ACL user run? Which of our own reads are refused? | |
| 12 | `start`, `load` | Start time and memory of each server; is seeding 1M keys quick enough for every CI run? | |

Also answer, by hand: what `SCAN … TYPE` does with an unknown type (the documentation page did not say), and whether `COMMAND DOCS` on Redis 8 lists
module commands.

## 11. Sessions

| Session | Slice | Needs | Work | Done when |
|---|---|---|---|---|
| **1** | **S0** spike | – | Run the existing spike, fill in §10, correct this plan | Every row of §10 answered; the gate of D1 decided |
| **2** | **P** prep | – | The `commandLines` seam in the webview and Core, no Redis code | No behaviour changes for the ten engines; full gate |
| **3** | **S1** fixture | 1 | Compose profile `redis`: Redis 8 (TLS, ACL), Redis 6.2 (plain), Valkey 9 (no sign-in), seed, secrets | `check.sh` passes on all three, also after a restart |
| **4** | **S2** language core | 1 | Tokenizer, splitter, command table and its generator, guard, redaction | Unit and bypass tests; the 3,000 lines of question 10 as a test |
| **5** | **S3** protocol client | 1 | Reader, writer, limits, connection, command, reader, TLS, `FakeRedisServer` | Frame, value, failure and fuzz tests; client tests on the fixture |
| **6** | **S4a** engine, sidecar | 2–5 | Enums, contract, provider, shapes, databases, refusals, self-test | Sidecar suites and integration tests on the three servers |
| **7** | **S4b** engine, webview | 6, same branch | Every exhaustive table, language, dialog, explorer rows, results | Full gate; not in the picker; S4a and S4b merge together |
| **8** | **S5** keys, sidecar | 7 | `keys.scan`, `keys.info`, budgets, exact bytes | Integration tests on 1M keys; bounds tests |
| **9** | **S6** key browser UI | 8 | Pane, folders, filters, open a key, row menu | Vitest, keyboard and screen-reader checks |
| **10** | **S7** editor | 7 | Completion, argument help, hover, live checks, key names seen | Vitest and xUnit; metrics #4 and #5 for Redis |
| **11** | **S8** SSH, cluster, failures | 7 | Tunnel, one-node cluster fixture, `MOVED`, every row of §8 on real servers | Tunnel tests on Windows and Linux; failure suite |
| **12** | **S9** bench and smoke | 9, 10 | `run.mjs --redis`, `smoke-ui.mjs --redis`, CI job | First measured rows of §12 in ARCHITECTURE §14 |
| **13** | **S10** release gate | 11, 12 | `/qrm-security`, `/qrm-stress`, fixes, gate table | Every area Supported or Refused, with evidence |
| **14** | **S11** exposure | 13, R9 | Flag off, docs, README, release note | CI `release-smoke` green on every system |

Sessions 1 and 2 do not depend on each other. After session 1, sessions 3, 4 and 5 can go in any order, and after session 7 so can 8, 10 and
11. One heavy job at a time on this computer: no bench beside a test run.

**Do not add the enum values before session 6.** `EngineRegistryTests` needs a provider for each value, and the webview does not compile
until session 7 has filled its tables. That is why sessions 6 and 7 share one branch.

### Details per session

**1 · S0.** Work in the existing worktree. Read `servers.sh` first: it makes and removes only containers named `qrm-s0-*`. The three images were on this
computer on 2026-12-28. Commit the spike on its own branch (never merged) so it cannot be lost. `scan` loads 10M keys: check free
memory first. Remove the containers at the end.

**2 · P.** Useful alone: it finds where "every dialect is SQL" is assumed. List the places first (§9's `git grep`, `complete.ts`, `runnable.ts`,
`editorActions.ts`, `nameChecks.ts`, snippets, ER diagram, `tree.ts`), then put one trait in front of them. Test with a made-up trait value, not a fake engine.

**3 · S1.** Ports 16379 to 16381 on 127.0.0.1, images pinned by digest. Passwords through `fixture-secrets.mjs`. Seed: 1M small keys with prefixes, one of
each type, a 1M-item list and hash, binary names and values, keys with an expiry, one key of 50 MB.

**4 · S2.** Bypass tests to write first: quotes and `\x` escapes in the command name, upper and lower case, blanks before it, `FLUSHALL` inside
`MULTI`, a comment sign inside quotes, a line end inside quotes, `\r` alone, a BOM.

**5 · S3.** The fake server can split replies at any byte, stall, drop, lie about lengths, nest deeply and count writes. Fuzz: random bytes never hang, crash
or grow memory past the limit.

**6 · S4a.** Join the existing suites: `CancelRecoveryTests`, `EngineRegistryTests`, `ConnectionStringPasteMatrixTests`, `SecretRedactionTests`,
`SecretAtRestMatrixTests`, `ProviderTlsHardeningTests`, `PooledDatabaseTests`, `SessionTraceTests`, `OutcomeUnknownTests`. Suites that loop over every engine and test SQL
leave Redis out by name, with the reason. `redis ok` goes into the marker loops of both `ci.yml` and `release.yml`.

**7 · S4b.** Work through the compiler's errors first, then the tables that do not fail. Look at the dialog, explorer, a run and a refused feature in the browser.

**8 · S5.** Measure the 300 ms budget against question 9. A key deleted while browsing, a changed type and a server restart are cases, not surprises.

**9 · S6.** The list stays smooth with 100,000 loaded keys; closing the pane frees them. A cap on loaded keys, with a text when it is reached.

**10 · S7.** Suggestions of key names come only from the open browser's memory. Nothing is asked from the server on a key press.

**11 · S8.** The cluster fixture is one node with all slots plus one with none, so `MOVED` is real. Opt-in in CI if it is slow.

**12 · S9.** The smoke: connect, `SET` / `GET`, a hash, browse and open a key, Cancel a `BLPOP`, run again, `FLUSHDB` on Production shows the dialog and Cancel keeps the
keys.

**13 · S10.** Probes to include: a server that names other addresses, huge and deep replies, key names with control characters or markup, a key name that looks like
a command, secrets in every redaction form.

**14 · S11.** §13's last row. The release note is in easy English (CLAUDE.md §6) and says what is not available yet.

### State of the work

| Session | State | Branch | Evidence |
|---|---|---|---|
| 1 · S0 | Code found, answers missing | `redis/s0-spike` (untracked files) | `spike/redis-s0` in the worktree `redis-s0` |
| 2 – 14 | Not started | – | – |

## 12. Performance targets

First proposals, copied from the other engines where a metric exists. Measured first in session 12; no claim before that.

| Id | Measured as | Target |
|---|---|---|
| 3.redis | `LRANGE` of 1M items, execute → first batch | ≤ 1 s |
| 15.redis | `query.cancel` 200 ms into a `BLPOP … 0` → `query.done` | ≤ 500 ms |
| 11cold.redis | First command on a cold connection, TLS | ≤ 300 ms |
| new: key page | `keys.scan`, first 1,000 keys with type and expiry, on 1M keys | ≤ 500 ms |
| new: rare pattern | `keys.scan` for a pattern without a match returns control | ≤ 500 ms a page |
| new: other clients | Another client's `PING` while the browser scans, p99 | Set after question 9 |
| new: browser list | Scroll with 100,000 loaded keys | p95 ≤ 16 ms |
| 4, 5 | Tier-1 and tier-2 completion with the whole command table | p95 ≤ 5 ms, ≤ 150 ms |
| 17 | Installer size | ≤ 120 MiB; ask the owner above +3 MiB |

## 13. Docs to change

| Session | Docs |
|---|---|
| 1 | §10 of this file, and every **[S0]** mark |
| 2 | ARCHITECTURE §12 (the trait) |
| 4 | THIRD-PARTY-NOTICES (Valkey's command files) |
| 6, 7 | ARCHITECTURE §2, §3, §5, §6, §7, §13 (D2), §16 (own client, no SQL, no cancel, refusals) |
| 8, 9 | ARCHITECTURE §5 (`keys.*`), §8 (keys are never stored), §10, §16 (R7) |
| 10, 11 | ARCHITECTURE §9, §13.4 |
| 12, 13 | ARCHITECTURE §14 rows, "Redis release gate" |
| 14 | CLAUDE.md §2, README, `package.json`, `Cargo.toml`, `tauri.conf.json`, engine lists in `.claude/skills` and the bug report form, OPEN-ITEMS (one entry per refused feature), release note, [plans README](README.md) |

## 14. After the first version, in this order

1. **Activity monitor**, read only: `INFO`, clients, `SLOWLOG`, memory and hit rate. Killing a client later.
2. **Messages tab:** `SUBSCRIBE` and `MONITOR` as a bounded stream with Stop.
3. **Cluster:** following other nodes, once a rule for D2 is agreed.
4. **Editing a value or an expiry** in the grid, with a check that the value has not changed since it was read.
5. **Client certificates**, then Sentinel.
6. **Import**, and search indexes (`FT.*`) in the explorer.

## 15. Risks

| Risk | Answer |
|---|---|
| SQL is assumed in more places than the traits show | Session 2 comes before any Redis code and finds them |
| Browsing slows a production server | `SCAN` only, a time budget per page, other clients' `PING` measured, no `MEMORY USAGE` in lists |
| A command runs in the wrong database | D5: ask or drop the connection; tests with scripts and `EXEC` |
| Our parser meets a hostile or odd server | Limits, fuzz test, `redis-cli` as the reference on three servers |
| Key names leak into a file | D7, and a test that searches `store.db`, logs and the crash dump for a marked key |
| Redis's name and files | R8 and D9; the logo and Redis 8's command files are not used |

## 16. Sources

Read 2026-12-28; check again before use.

- [RESP specification](https://redis.io/docs/latest/develop/reference/protocol-spec/), [HELLO](https://redis.io/docs/latest/commands/hello/), [RESET](https://redis.io/docs/latest/commands/reset/), [SCAN](https://redis.io/docs/latest/commands/scan/), [transactions](https://redis.io/docs/latest/develop/using-commands/transactions/), [CLIENT NO-TOUCH](https://redis.io/docs/latest/commands/client-no-touch/), [CLIENT UNBLOCK](https://redis.io/docs/latest/commands/client-unblock/)
- [COMMAND DOCS](https://redis.io/docs/latest/commands/command-docs/), [COMMAND INFO](https://redis.io/docs/latest/commands/command-info/), [key specifications](https://redis.io/docs/latest/develop/reference/key-specs/)
- Versions: [Redis releases](https://github.com/redis/redis/releases) (8.12.2 newest), [Valkey releases](https://github.com/valkey-io/valkey/releases) (9.2.2 newest). The pages do not say how long a line is supported
- Licences: [Redis](https://redis.io/legal/licenses/), [Valkey](https://raw.githubusercontent.com/valkey-io/valkey/unstable/COPYING), [Valkey's command files](https://github.com/valkey-io/valkey/tree/unstable/src/commands) (their README says they were not meant for direct use, so the generator must check what it reads)
- Name: [Redis trademark policy](https://redis.io/legal/redis-trademark-policy/). It does not address desktop clients or logo use by third parties; its contact is legal@redis.com
- Driver: [StackExchange.Redis](https://www.nuget.org/packages/StackExchange.Redis) and its [page on blocking commands](https://github.com/StackExchange/StackExchange.Redis/blob/main/docs/PipelinesMultiplexers.md)
