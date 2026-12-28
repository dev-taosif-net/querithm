# Redis and Valkey support (Phase D9)

Status: **the spike (session 1) and the `commandLines` trait (session 2) are done, 2026-12-28; there is no Redis code yet.** Written 2026-12-28 from the code at `9c5e40e5`, the Cassandra plan and the pages in §16.

Goal: Redis as the eleventh engine, and the first one without SQL. A user connects over TLS, browses keys by prefix and type,
opens a key in the grid, and runs Redis commands with completion, Cancel and Production guards. What Querithm cannot do safely
is refused with a reason.

**No server was run for the first draft.** Session 1 then ran Redis 8.12.2, Redis 6.2.24 and Valkey 9.2.2 and corrected it: the answers are in
§10, and a line marked **[S0]** was settled there. Repo facts were read in the code.

## 1. How to work with this plan

One session does one row of §11, in order. Each session starts with this prompt (change the number):

> Read CLAUDE.md, docs/plans/redis.md and the Redis entries of docs/OPEN-ITEMS.md. Do session **N** of §11 and nothing after it.

Every session:

1. **Starts** by reading §3 (decisions), §4 (design), its own row and block in §11, and the state table at the end of §11.
2. **Works** on the one branch `redis/d9` (the owner's choice, 2026-12-28), in vertical slices (CLAUDE.md §5), tests with the code.
3. **Ends** with the gate of CLAUDE.md §5, `/review-fix`, the docs of §13, open work written to [OPEN-ITEMS](../OPEN-ITEMS.md), and
   its row in the state table filled in: branch, date, what ran, what was not run and why. The next session continues from that table alone.
4. **Merges** into `dev` only when the owner says so. The engine stays hidden behind `dev.engines` until session 14.

If a session is too large, split it at a point where the tests pass, and write into the state table where it stopped.

**The spike** is in the folder `spike/redis-s0` of `redis/d9` (merged there from `redis/s0-spike`). It is throwaway code, no part of the app; whether it goes to `dev` too is asked before that merge: a small RESP3 client, 18 test
modes, a script for the three servers, and in `results/` what every mode printed.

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
| R1 | Own RESP3 client, or StackExchange.Redis 3.6.0 (MIT)? | Own client: S0 passed the gate of D1 on 2026-12-28 | One connection per borrow, Cancel, `SELECT`, streaming large replies and limits on hostile replies all need the socket | S3 |
| R2 | Lowest versions | Redis 6.2, Valkey 8 | `HELLO` came with 6.0, `RESET` and `CLIENT INFO` are in the 6.2 line; below that a second protocol path is needed | S1 |
| R3 | Is `DEL` / `UNLINK` confirmed as destructive? | Only with more than one key, or on Production | One named key is like a `DELETE` with a key. Asking on each one teaches people to click through | S2 |
| R4 | Does a script stop at the first error? | Yes | As Cassandra; later commands may depend on it. `redis-cli` goes on, so say it in Messages | S4 |
| R5 | Default TLS mode | Verify full, as every engine (§13 rule 2) | Many local servers are plain, so the error text must name *Disable* and say what it gives up | S4 |
| R6 | Follow a cluster's other nodes? | No in the first version | It means dialling addresses a server sends, which D2 forbids. It needs its own rule and tests | S4 |
| R7 | Key names over JSON-RPC, or Arrow? | JSON-RPC, at most 1,000 a page (D7) | They fill a tree, like table names. Values always go as Arrow. Needs a §16 entry | S5 |
| R8 | Name in the UI | "Redis / Valkey", like "MySQL / MariaDB", with our own mark | Redis's policy allows truthful naming; it does not say a third party may use the logo | S4 |
| R9 | Expose the engine | After S10, if every area is Supported or Refused with evidence | Same process as the last four engines | S11 |
| R10 | Cancel of a command that takes an element (`BLPOP` and the like): only close the socket, or first send `CLIENT UNBLOCK` on a second connection? | `CLIENT UNBLOCK` first, at most 1 s, then close (D11) | With the socket closed alone, an element that arrives at the same moment is gone from the list and nobody saw it (§10, question 5). The price: a second sign-in while cancelling, also through the SSH tunnel | S3 |

## 4. Design decisions

**D1. Querithm speaks RESP3 itself.** One `RedisConnection : DbConnection` is one TCP socket with one command, or one `MULTI` block,
in flight. The Cassandra provider is the pattern.

| | Own client (recommended) | StackExchange.Redis 3.6.0 (fallback) |
|---|---|---|
| Fit with Core's pool | One pooled connection = one socket | One shared connection for all callers; a second pool under ours |
| `SELECT`, `WATCH` | Belong to the connection | Must be kept apart per tab by hand |
| Blocking commands | Any | Its docs: they never run on the shared connection; a small set of leased ones, marked experimental |
| Large replies | Items go to Arrow as they arrive | Not checked: the gate held, so the fallback was not spiked |
| Cancel | We close the socket | Not checked |
| New dependencies | None | The package, RESPite, System.IO.Hashing; trimming to be proven |
| Cost | We own a parser of untrusted bytes | Less code, more workarounds |

*Gate for our client:* in S0 every reply equals what `redis-cli` prints on all three servers, TLS and sign-in work, one million items
stream with bounded memory, and Cancel ends a stuck read. If a point fails, stop and ask the owner.

**The gate held on 2026-12-28, on all three servers** (§10, questions 1 to 4). The spike's protocol code is 363 lines, without limits on total
bytes, ADO.NET classes or shapes. One lesson for S3: a `GET` of 50 MB
raised its working set by 126 to 167 MB, because it grows a buffer by doubling and then copies it. The real reader must not.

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

The quote rule is Redis's. Valkey 9.2.2 is looser: it joins `"a"b` to `ab` and turns an unquoted `{"a":1}` into `{a:1}` without a word. We refuse
both on every server, since nothing is then changed silently; the text for this case is "A closing quote must be followed by a blank, so nothing was sent."

Reading is by a tokenizer over the text, never regex. The sidecar and the webview each have one, held to one shared list of cases.

**D4. `MULTI … EXEC` is one unit.** The splitter returns the block as one batch, and the client writes it in one go. A `MULTI`
without `EXEC` or `DISCARD` is refused: "This MULTI has no EXEC, so nothing was sent." `WATCH` works inside one run; the connection is
closed after it, so nothing leaks to another tab. After `EXEC`, each command is one result row (command, reply, error), and a failed one
adds: "{n} of {m} commands failed. Redis does not roll back, so the others took effect."
**`SELECT` inside a block is refused:** "Write SELECT before MULTI, so nothing was sent." A `SELECT 99` that fails in `EXEC` does not stop the block, so a `FLUSHDB` after it
would empty the old database.

**D5. A database is a number.** Names are `db0` to `db15` (or what `CONFIG GET databases` says). Managed servers often refuse `CONFIG`, so
the list then falls back to `INFO keyspace` plus `db0` plus the profile's own. A user with only `@read` gets neither **[S0]**: then it is `db0` and the profile's own, and
`DBSIZE` gives the number of keys of the database the connection is in. `SELECT n` in a script works and moves the tab.
**Only `SELECT` itself and a `SELECT` inside an `EXEC` that ran move the connection [S0].** A `SELECT` in `EVAL` or `FCALL` ends with the script, also when
the script fails or runs inside `EXEC`; after `DISCARD` or an aborted `EXEC` the database is the old one. Since D4 refuses it inside a block, the client knows the database from the replies: the last
`SELECT` that was answered `OK`. A `SELECT` that fails always stops the run, whatever R4 says. It does not ask `CLIENT INFO`, which a read-only user may not run. If it cannot know the database, it
drops the connection: the next command must never run in the wrong one. A tab with no
database chosen is in `db0` and never inherits another (ARCHITECTURE §6 rule 2).

**D6. No retry, ever.** `INCR` or `LPUSH` could apply twice. A write that was sent and not answered is told as "may or may not have
been applied".

**D7. Keys are not metadata.** A server can hold hundreds of millions, and key names are user data (often user ids or e-mail addresses).
- Keys never enter `store.db`, the metadata snapshot, logs or crash dumps. They live in memory for the open browser only.
- The browser reads pages with `SCAN`, never `KEYS`. A page ends at 1,000 keys or 300 ms of looking, whichever is first, and says how many
  keys were looked at. `SCAN` may return a key twice (documented), so pages are de-duplicated.
- `SCAN` without a `TYPE` filter plus one pipelined `TYPE` and `PTTL` per key. No `MEMORY USAGE` and no size until a key is opened.
- Browsing does not change which keys the server evicts **[S0]**: `SCAN`, `TYPE`, `PTTL`, `EXISTS`, `MEMORY USAGE` and `OBJECT ENCODING` do not mark a key as used.
  `HLEN` does (the other length commands were not tried), so `keys.info` sends `CLIENT NO-TOUCH ON` first where it exists (both newer servers; 6.2 has none)
  and goes on when it is refused. It sends `OFF` before the connection goes back to the pool, and closes it if that fails: else the user's own reads would no longer mark keys. Opening a key is a read of the user's and marks it.
- `SCAN` uses `COUNT 1000`: about 290,000 to 370,000 keys looked at in 300 ms, while another client's `PING` stays under 2 ms at p99. `COUNT` is only a hint, so a reply can bring more keys than the page
  or its 4 MB may hold. The cursor has then moved past them: the sidecar keeps the surplus for the next page and never drops it. At 10,000 it is about 5 to 8 ms, at 100,000 about 42 to 49 ms.
- `SCAN … TYPE x` with a type the server does not know is an empty list on Redis and an error on Valkey, so the type filter offers `JSON` only where a key of that type or its module was seen.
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

**D11. Cancel, by kind of command [S0].** Closing the socket ends our wait: median under 1 ms, at most 6 ms. The same path serves the command timeout, closing the tab and shutdown.
What the server does then differs:

| Command | After the socket is closed | So Cancel |
|---|---|---|
| A read, a write | The server finishes it (`KEYS *` on 1M keys: 62 to 123 ms more; a write was not tried) | Closes the socket |
| `BLPOP` and the others that wait and take | The server drops the wait within 7 ms, but an element that arrives at that moment is lost | R10: `CLIENT UNBLOCK` on a second connection, read the last reply, show the element if there is one; if the server refuses or is silent for 1 s, close and say so |
| `BLMOVE`, `BRPOPLPUSH` | The wait ends. An element that arrives at that moment should be moved to the other list, not lost; not tried, S3 tests it | Closes the socket and says that an element may have been moved |
| `XREAD BLOCK`, `WAIT` | The wait ends, nothing is taken (`WAIT`: only our side was looked at) | Closes the socket |
| `EVAL`, `FCALL` | **The script goes on and blocks every client**, for ever if it is endless (`FCALL` assumed the same) | Closes the socket and says so, naming `SCRIPT KILL` |

The commands that wait and take are `BLPOP`, `BRPOP`, `BLMPOP`, `BZPOPMIN`, `BZPOPMAX`, `BZMPOP` and `XREADGROUP` (its entries stay in the group's pending list); only `BLPOP` was measured. The second connection goes to
the profile's own endpoint (D2) and needs the right to `CLIENT UNBLOCK`, which a user with only `@read` does not have. The id of the waiting connection comes from `HELLO`'s reply, since such a user may not run `CLIENT ID` either. Inside `MULTI` and scripts these commands do not wait.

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
- Items go to Arrow as they arrive. The server sends the whole reply whatever our row limit is. Past the limit the client reads and drops up to 1 MB,
  then it closes the connection and opens a new one in the same database **[S0]**: dropping cost 6 to 9 ms for 1.3 MB and 155 ms for 26 MB, a new connection 1.2 to 1.7 ms plain and 7 to 15 ms
  with TLS, all on one computer. So 1 MB fits TLS; on a plain local line about 0.3 MB costs as much as a new connection. The reply names its number of items but not their size, so an estimate may close earlier but never
  waits longer. S3 measures it again through a slower line. A connection that is `Kept` (§6.2: `WATCH`, `READONLY`, `CLIENT …`), or that has replies of the same write still to come, is never closed for this.
- **A command that takes what it returns** (`LPOP k n`, `RPOP`, `SPOP`, `ZPOPMIN`, `LMPOP`, `XREADGROUP`, `GETDEL` and the like, from the command table) does not follow the row limit, since what is dropped is gone. Its
  rows are all kept up to the grid's own hard limit, and past it Messages says how many elements were removed from the server and not shown.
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
| `OpenAsync` | Connect, TLS, then `HELLO 3 [AUTH user password] SETNAME querithm` in one write, with `SELECT n` **only when n is not 0**: a read-only ACL user may sign in but not `SELECT` **[S0]**. `HELLO`'s `mode` finds Sentinel and cluster |
| `ValidateAsync` | `PING`. **Any reply means alive**, `NOPERM` too: a user with only `@read` may not `PING` **[S0]** |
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
  Disable (warned). "Prefer" is refused. Never fall back to plain text. **[S0]** A Redis without TLS (6.2 and 8) never answers a
  TLS greeting, Valkey answers at once with an error, and a TLS port closes a plain connection at once. So the handshake has a time limit of its own; when it ends or fails, one plain `PING`
  on a second connection, with no name and no password, tells whether the server speaks plain Redis: any well-formed reply does (`PONG`, `NOAUTH`, `NOPERM`, `BUSY`, `LOADING`).
- **Password.** Sent only after TLS is settled and only to the profile's endpoint. Blank user name means the `default` user. A server that
  needs one and gets none has its own text. The reverse cannot be told: a Valkey user without a password accepted any password **[S0]**.
- **Hostile replies.** Limits on line length, item count, depth, total bytes and error text, each with a test. A length from the server never
  sizes a buffer.
- **Redaction before history:** `AUTH`, `HELLO … AUTH`, `ACL SETUSER` (`>pw`, `<pw`, `#hash`), `CONFIG SET` of `requirepass`, `masterauth`,
  `tls-key-file-pass` and the like, `MIGRATE … AUTH / AUTH2`. Refused commands are redacted too, since their text may still be kept.
- **Logs.** No command text, key name or value.
- **Injection.** The browser sends keys and patterns as RESP arguments, never as text. A command written into a tab goes through one
  quoting function with a round-trip test: any bytes in, the same bytes sent.
- **SSH.** One socket per open. Two extra ones exist: Cancel of a waiting pop (D11, if R10 is yes) and the plain `PING` after a failed handshake. S8 checks both through the tunnel, on macOS too.
- **Not in the first version:** client certificates, Entra or IAM tokens, Unix sockets. Each is refused with its reason.

## 8. When things fail

| Failure | The user reads | Connection |
|---|---|---|
| Server down at open | Host and port could not be reached | – |
| Plain server, TLS expected (told by the plain `PING` of §7) | "This server did not answer with TLS. If it has none, choose Disable: your password and data then travel unencrypted." | – |
| TLS server, Disable chosen: closed at once without an answer | "The server closed the connection without an answer. If it uses TLS, choose Verify full." | – |
| Wrong password (`WRONGPASS`), sign-in needed (`NOAUTH`) | Sign-in failed, with which of the two | Dropped |
| `NOPERM` | The server's text: the command or key the user may not use | Kept |
| Connection lost, read | The rows so far, and that the rest was not read | Dropped |
| Connection lost after a write was sent | "The command may or may not have been applied. Check before running it again." | Dropped |
| Connection lost during a `MULTI` block | The same: the server may have received `EXEC` | Dropped |
| Cancel, command timeout (commands of the next two rows: as there) | "Stopped waiting. Redis has no cancel, so the server may still finish this command." | Dropped |
| Cancel of `BLPOP` and the like (D11) | The element, if one came; nothing more if the wait ended cleanly. When `CLIENT UNBLOCK` could not be used: "Stopped waiting. An element that arrived at the same moment may have been removed from the list without being shown." | Dropped |
| Cancel of `EVAL`, `FCALL` | "Stopped waiting. The script may still be running and block this server for every client. SCRIPT KILL stops it if it has written nothing." | Dropped |
| `BUSY` (a script runs) | "A script is blocking this server. SCRIPT KILL stops it if it has written nothing." Never sent by Querithm itself. On Redis the sign-in is answered with `BUSY` too, on Valkey it works **[S0]**. Until the server's own limit (5 s) it says nothing and clients just wait | Kept |
| `LOADING`, `MISCONF`, `OOM`, `READONLY`, `CLUSTERDOWN` | The server's text and one sentence on what to do | Kept |
| `MOVED`, `ASK`, `CROSSSLOT` | §2, with the address as text | Kept |
| Reply Querithm cannot read | The server sent a reply Querithm cannot read | Dropped |
| Key gone or changed type between browsing and opening | "This key no longer exists" / the new type, and the row is refreshed | Kept |
| SSH tunnel lost, sidecar restart | As every engine | Dropped |

Every row gets a test with a fake server, which also proves that each write arrives **exactly once**.

## 9. Webview

- **Connection dialog.** Host, port 6379, user name (optional), password, database number, TLS. Pasting a `redis://` URI fills it.
- **Explorer.** Under a server: `db0 · 1,204 keys` (from `INFO keyspace`; without the right to it, `DBSIZE` for the open database and no number for the others), then **Keys** (opens the browser). No Tables or Views folders.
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

## 10. Spike S0 (done 2026-12-28)

Run on throwaway containers of Redis 8.12.2 (TLS, ACL users), Redis 6.2.24 (plain, password) and Valkey 9.2.2 (plain, no password), on a laptop that also ran
two SQL Server containers: the times are of one computer without a network and only show the size of things. §12 is measured in session 12. The number is the
question in `spike/redis-s0/Program.cs`; what each mode printed is in `spike/redis-s0/results/`.

| # | Mode | Question | Answer (all three servers unless named) |
|---|---|---|---|
| 1 | `types` | Do our decoded replies equal what the server's own command line prints? | **Yes: 95 of 95 groups of commands** (nested, binary, error, `MULTI` replies), after evening out blanks: a line break that the 6.2 program leaves out, and the line ends of `INFO` and `MEMORY DOCTOR`. Two replies could not be compared everywhere: `redis-cli` (both versions) stops at attributes, and all three programs stop at a big number. Ours reads both. A push was dropped, as planned |
| 2 | `signin` | Sign-in, name and `SELECT` in one write; ACL user; wrong password; none needed; TLS; time per open | **Yes.** `HELLO` signs in the read-only user, whose `SELECT 0` is then refused (`NOPERM`). Wrong password: `WRONGPASS`; none: `NOAUTH`. Valkey's user without a password takes any password. TLS 1.3; wrong name and unknown CA are refused. Median open 1.7 ms plain, 15.4 ms with TLS |
| 3 | `load`, `big` | One million items: first 1,000 and all, peak memory; dropping the rest against a new connection | List (27 MB): first 1,000 after 35 to 56 ms, all after 207 to 354 ms. Hash (38 MB): 69 to 258 ms and 309 to 520 ms (medians). **Managed heap at most 6.6 MB.** Dropping the rest: §5. A 50 MB value: 297 to 350 ms |
| 4 | `cancel` | Does closing the socket end our wait? What does the server do afterwards? | **Yes:** the socket alone, 60 times on each server, median 0.6 to 0.9 ms, at most 6 ms (`again`); with the read's token cancelled too, 0.2 to 1.2 ms. `KEYS *` on 1M keys runs on for 62 to 123 ms; a waiting `BLPOP` or `XREAD` is gone after 4 to 7 ms; **an endless script runs on** until `SCRIPT KILL`, and one that has written cannot be killed (`UNKILLABLE`) |
| 5 | `lose`, `stall` | Can a cancelled `BLPOP` lose an element? Is `CLIENT UNBLOCK` safer? Why did the check hang? | **Yes: with a push within 2 ms of the cancel, 104 to 132 of 300 elements were lost. With `CLIENT UNBLOCK`: 0 of 300 on each server**, and 0 of 900 more on Redis 8. The hang did not come back (2,400 rounds of the old wait, 6,006 of `stall`). The old wait had a fault that would hang: in RESP3 `CLIENT LIST` starts with `txt:`, so a client on its first line was never found. That it was the cause is not proven: our client was never on the first line |
| 6 | `wrongport` | Plain greeting to a TLS port and the reverse | Plain to TLS: closed at once without an answer, 40 of 40. TLS to plain: **Redis 6.2 and 8 stay silent** (nothing in 8 s, 40 of 40, on 6.2; nothing in 6 s, 3 of 3, on 8), Valkey answers an error at once. A plain `PING` gives `PONG` or `NOAUTH` in under 30 ms |
| 7 | `select` | What moves the connection to another database? What may a script not call? | `SELECT`, and `SELECT` in an `EXEC` that ran. **Not `EVAL`, not `FCALL`** (6.2 has no functions). A script may not call `MULTI`, `AUTH`, `HELLO`, `RESET`, `QUIT`, `SUBSCRIBE`, `MONITOR`, `CLIENT REPLY`, `WATCH`, `EVAL`, `SHUTDOWN`, `DEBUG`, `CONFIG`. **It may call `FLUSHDB`**, so the guard is right to ask on `EVAL` |
| 8 | `touch` | Which reads mark a key as used, and does `CLIENT NO-TOUCH` stop that? | Mark: `HLEN`, `HSCAN`, `HGETALL`, `HGET`, `DUMP`, `HTTL`, a script's read. Do not: `TYPE`, `TTL`, `PTTL`, `EXISTS`, `MEMORY USAGE`, `OBJECT …`, `SCAN`. `NO-TOUCH` stops all of them on Redis 8 and Valkey; 6.2 does not have it. Seen through the idle time; counting policies (LFU) were not tried |
| 9 | `scan` | `SCAN` at `COUNT` 10 to 100,000: keys per second, and what another client's `PING` waits | 10M keys on Redis 8 and Valkey, 1M on 6.2. `COUNT 1000`: 0.96 to 1.22M keys a second, `PING` p99 1.4 to 2.0 ms (idle 0.9 to 1.2). `COUNT 10000`: 2.1 to 3.0M, p99 4.9 to 7.6 ms. `COUNT 100000`: 2.6 to 3.8M, p99 42 to 49 ms. A page of 1,000 keys with types: median 2.0 to 2.6 ms |
| 10 | `quotes`, `inline`, `valid` | Do 3,000 lines split into the same arguments? | **Redis 6.2 and 8: 3,000 of 3,000**, against `redis-cli` and against the server's own inline splitter; 2,159 of these lines are wrong on purpose or by chance and refused by both. **3,000 valid lines with 8,940 arguments: all equal on all three.** Of the first 3,000, Valkey 9.2.2: 2,634 against its server; it takes 362 lines that we refuse (D3), and in 4 it drops a raw byte `0xFF`, where we send what was typed |
| 11 | `role` | What may a user with `+@read ~app:*` run? | Its keys' reads, `TYPE`, `TTL`, `MEMORY USAGE`, `SCAN`, `KEYS`, `DBSIZE`. **Refused: `PING`, `SELECT`, `INFO`, `CONFIG`, `COMMAND`, `CLIENT …`, `ACL …`, `MULTI`**, so each of our own reads needs a way on without them. `SCAN` also names keys the user may not read, whose `TYPE` is then refused |
| 12 | `start`, `load` | Start time and memory; is seeding 1M keys quick enough for CI? | `docker start` to the first sign-in 0.3 to 0.7 s, 4 to 6 MB empty. **1M keys in 2.4 to 2.8 s**, a list and a hash of 1M in 3.3 to 3.4 s, 145 to 184 MB with all of it: quick enough for every run |

By hand:
- **`SCAN … TYPE` with an unknown type:** an empty list on Redis 6.2 and 8, the error `unknown type name` on Valkey. Upper and lower case do not matter.
- **`COMMAND DOCS` on Redis 8 lists module commands,** with arguments and `"module" => "ReJSON"`. The modules load only when the image starts its own way: with `redis-server` and our
  configuration as the entry point there are 316 commands and no `JSON.*`, with the image's default 461. Session 3 must start Redis 8 so that JSON is there. All of `COMMAND DOCS`
  (316 commands) is 275 KB and took 15 and 26 ms. 6.2 has no `COMMAND DOCS`.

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

**1 · S0.** Done; §10. `spike/redis-s0/servers.sh` makes and removes only containers named `qrm-s0-*`.

**2 · P.** Useful alone: it finds where "every dialect is SQL" is assumed. List the places first (§9's `git grep`, `complete.ts`, `runnable.ts`,
`editorActions.ts`, `nameChecks.ts`, snippets, ER diagram, `tree.ts`), then put one trait in front of them. Test with a made-up trait value, not a fake engine.
Done. ARCHITECTURE §12 "Command dialects" says what is off and where. What the trait leaves for later sessions:

| Place | Now, where the trait is set | Filled by |
|---|---|---|
| `EngineTraits.CommandLines` (sidecar), `DIALECTS.redis.commandLines` (webview) | `false` for every engine | 6 and 7: set both to true |
| `LanguageWarmup.TextFor` | An empty script | 6: a harmless Redis script |
| `CompletionFilter` (Core) reads the typed word with SQL's rules | Not changed: a name such as `user:1` is cut at the `:` | 10: a word rule of the dialect |
| `statementBoundsAt`: Run statement and its mark | Nothing at the cursor, so Run statement does nothing and says nothing | 10: the line or the `MULTI` block at the caret (§9); until then 7 greys it with a reason |
| `runnableKind`: does the text hold anything to run | Every text that is not blank is sent, a script of `#` lines too | 7: `#` lines alone run nothing, as comments elsewhere |
| `computeCommentEdits` | Refused with a reason | 10: `Ctrl+/` writes `#` |
| `firstStatementLine`, `statementTitle`: the line in Ctrl+P, a tab's title | Empty, no title | 7, without the arguments of a command that holds a secret (D7) |
| Completion, hover, argument help: `sqlContext` in `providers.ts` | Nothing, and the sidecar is not asked | 10: providers of the language `redis`; until then the subtitle of `SnippetsPanel` ("Type a snippet's prefix in the editor") is wrong for a Redis tab |
| "Copy as IN (…) clause" (`ResultsPanel.tsx`, `ResultGrid.tsx`) | Not changed: writes SQL | 7: not offered |
| Notebooks: Markdown export fences a cell as `sql` (`exportNotebook.ts`), labels say "SQL cell" | Not changed | 7 |
| `MetadataService.NoteRun` (Core) looks for SQL words in each run's text | Not changed; it only makes name checks say less, and these are off | – |
| About 100 `Record<Engine or Dialect, …>` tables, about 35 `Partial` ones | Not changed | 7: the first fail to compile; the second and every `=== "…"` are read by hand (§9) |
| `ActivityMonitor`'s `SELECT 1`, script headers with `--` in compare, import, grid edits, rename and plans | Not changed: reached only through features Redis refuses | 6: a test for each refusal |

**3 · S1.** Ports 16379 to 16381 on 127.0.0.1, images pinned by digest. Passwords through `fixture-secrets.mjs`. Seed: 1M small keys with prefixes, one of
each type (JSON too: load the modules, §10), a 1M-item list and hash, binary names and values, keys with an expiry, one key of 50 MB.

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
| 1 · S0 | **Done 2026-12-28** | `redis/d9` (from `redis/s0-spike` and `redis/s0-answers`; not pushed) | §10; the gate of D1 held on the three servers. Not run: the fallback driver, a slow network, macOS, LFU eviction. New question for the owner: R10 |
| 2 · P | **Done 2026-12-28** | `redis/d9` (not pushed) | `commandLines` in `engines.ts` and `EngineTraits.CommandLines`, false for all ten engines. Vitest 14,250 passed, 1 skipped; `dotnet test sidecar` 15,942 passed, 809 skipped (they need Docker). Integration, the PostgreSQL and MySQL cases: 104 passed, 5 skipped, 8 failed because their servers were not up (PostgreSQL 17 and bare, MySQL 9.7, CockroachDB). UI smoke: all steps but the two through the SSH tunnel (the SSH container was not up). Bench `--tier1` (`bench/results/2026-12-28-12-01-24`): 2.97 / 4.16 / 0.24 ms, no regression. `/review-fix`: three rounds, no important finding. Not run: integration on SQL Server (port 14333 was another project's), MariaDB, TiDB, CockroachDB, Oracle, ClickHouse and Cassandra: their containers were down, and no provider or session code changed; `cargo audit` and the package check: no dependency changed |
| 3 – 14 | Not started | – | – |

## 12. Performance targets

First proposals, copied from the other engines where a metric exists. Measured first in session 12; no claim before that.

| Id | Measured as | Target |
|---|---|---|
| 3.redis | `LRANGE` of 1M items, execute → first batch | ≤ 1 s |
| 15.redis | `query.cancel` 200 ms into a `BLPOP … 0` → `query.done` | ≤ 500 ms |
| 11cold.redis | First command on a cold connection, TLS | ≤ 300 ms |
| new: key page | `keys.scan`, first 1,000 keys with type and expiry, on 1M keys | ≤ 500 ms |
| new: rare pattern | `keys.scan` for a pattern without a match returns control | ≤ 500 ms a page |
| new: other clients | Another client's `PING` while the browser scans, p99 | ≤ 5 ms (S0: 1.4 to 2.0 at `COUNT 1000`) |
| new: browser list | Scroll with 100,000 loaded keys | p95 ≤ 16 ms |
| 4, 5 | Tier-1 and tier-2 completion with the whole command table | p95 ≤ 5 ms, ≤ 150 ms |
| 17 | Installer size | ≤ 120 MiB; ask the owner above +3 MiB |

## 13. Docs to change

| Session | Docs |
|---|---|
| 1 | §10 of this file, and every **[S0]** mark |
| 2 | ARCHITECTURE §12 (the trait), §11 of this file (what is left for later sessions) |
| 4 | THIRD-PARTY-NOTICES (Valkey's command files) |
| 6, 7 | ARCHITECTURE §2, §3, §5, §6, §7, §13 (D2), §16 (own client, no SQL, Cancel by D11, refusals) |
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
| A command runs in the wrong database | D5: read it from the replies or drop the connection; tests with scripts and `EXEC` |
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
