# Cassandra under load: stress test and what came out of it (2026-12-25)

**Question asked:** does Querithm stay usable and keep its memory in hand when Cassandra is used hard: many tabs, whole reads of a
million rows, very large values, thousands of statements, cancels at any moment, and a node that stops answering?

**Short answer.** Yes, after five findings were fixed. In the final session (29 minutes, 37 stages) there was no page error, at most 2 frames over 100 ms in any stage,
every cancel ended within 243 ms, and the node survived. When the node itself stops for its garbage collection, the user waits with it: up to 65 s for one run. Before the fixes, a script of 20,000 SELECTs held the window for minutes, closed results of large values left up to 336 MB in the
background service, and one page of large rows could end a small node. Three of the five were older than Cassandra and are now fixed for all ten engines.

**Scope.** Branch `cassandra/s10-fixes`, commit `99855b8`; the stages with large values once more on `2b94481`. Cassandra 4.1.12 (plain) of the fixture, one node with 1 GB of heap and a limit of
2 GB. The shared parts (results panel, encoder, idle clean-up) are the same for all ten engines, and the fixes were made there. The other engines
were not put through the session. Laptop: 13th Gen Intel Core i5-1335U, 24 GB, Windows 11, Release build of the background service, the built web page in headless Chrome.

## 1. How it was tested

| Part | What | Where |
|---|---|---|
| A | A user's hour in short, three times over: 20 tabs × 3 runs of a 1,000,000-row table, every tab shown, a script of 12,000 lines typed in, 8 whole reads cancelled, 3,000 traced and 20,000 plain statements, all closed | A1 to A3 |
| B | No row limit: 1,000,000 rows whole, scrolled, closed, 30 s idle | B1, B2 |
| C | The node paused in the middle of a read; 20 runs cancelled at once | C1, C2 |
| D | Twelve attacks from a devil's advocate who read the code first: large values, one batch of 12,000 INSERTs, 20,000 result sets, 12 readers on 8 connections, 200 ALTER TABLE, 40 keyspaces, a list of 1,000,000 numbers, deleted rows | D1 to D12 |

Real keys and clicks, default settings unless the row says otherwise. Memory is private bytes, read every second. "Renderer nat → gc" is before and after
two forced collections of the page. Frames were counted in the page with `requestAnimationFrame`.

## 2. The §14 benchmark

`pnpm bench -- --cassandra`, medians of three runs each, on a quiet machine. "Before" is slice S9 on 2026-12-24, "after" is `2b94481`.

| Metric | Target | Before (three runs) | After (three runs) |
|---|---|---|---|
| 3.cassandra: first rows of the 1,000,000-row table | 1,000 ms | 50 / 46 / 46 ms | 51 / 46 / 45 ms |
| … that table whole | – | 3.1 to 3.5 s | 3.1 to 3.2 s |
| 3tls.cassandra: the same over TLS | 1,000 ms | 46 / 60 / 49 ms | 44 / 43 / 42 ms |
| 5.cassandra: suggestions with 600 tables (p95) | 150 ms | 15.8 / 15.7 / 15.9 ms | 23.3 / 12.2 / 17.6 ms |
| 9.cassandra: refresh of 600 tables | 3,000 ms | 287 / 306 / 288 ms | 246 / 281 / 264 ms |
| 9b.cassandra: refresh after one ALTER TABLE | 2,000 ms | 146 / 144 / 144 ms | 128 / 128 / 131 ms |
| 9lat, 9lat15.cassandra: refresh 10 ms away | 3,000, 1,000 ms | 594 / 537 / 567, 375 / 369 / 374 ms | 554 / 563 / 544, 372 / 377 / 367 ms |
| 11cold, 11lat.cassandra: first statement | 300, 100 ms | 65 / 69 / 65, 25 / 25 / 25 ms | 71 / 67 / 64, 25 / 25 / 25 ms |
| 15.cassandra: Cancel | 500 ms | 2.0 / 1.3 / 1.3 ms | 1.1 / 1.6 / 1.5 ms |

All targets are met. The fixes changed how every engine's rows are written, so SQLite and DuckDB were measured again too: no metric outside its target
and none more than 20 % slower than the run before. The metrics that need the other server engines were not run here; CI runs them.

## 3. The stress session

| Stage | What | Wall (s) | Renderer nat → gc (MB) | GPU (MB) | JS heap (MB) | DOM nodes | Listeners | Sidecar end, peak (MB) | Frame p95 (ms) | Worst frame (ms) | Frames > 100 ms |
|---|---|---|---|---|---|---|---|---|---|---|---|
| S0 | cold idle, no connection | 3.0 | 130.5 → 111.6 | 115.9 | 16.2 → 13.9 | 746 → 533 | 973 → 875 | 18.2, 18.2 | 16.9 | 25.7 | 0 |
| S1 | connect, read the catalog of 600 tables | 1.1 | 134.1 → 127.9 | 133.3 | 21.4 → 19.5 | 1597 → 1199 | 2447 → 1075 | 42.8, 42.8 | 16.8 | 50 | 0 |
| A1.1 | 20 new tabs, 3 runs each of the 1M-row table at the default row limit | 19.2 | 450.3 → 405.9 | 164.4 | 45.1 → 31.1 | 6404 → 5055 | 11630 → 7534 | 55.9, 60.8 | 16.8 | 33.2 | 0 |
| A1.2 | every tab shown, twice | 3.7 | 438.6 → 411 | 196.9 | 37.9 → 31.4 | 8473 → 4964 | 12255 → 7494 | 55.9, 55.9 | 17 | 33.2 | 0 |
| A1.3 | a script of 12,000 lines: 150 keys typed in its middle, a list opened after each word | 19.5 | 526.3 → 429.3 | 140.9 | 96.7 → 48.9 | 8354 → 6791 | 8452 → 7936 | 124.4, 171.4 | 16.9 | 49.9 | 0 |
| A1.4 | 8 whole reads of 1,000,000 rows at once, typing meanwhile, all cancelled | 11.0 | 822.4 → 834.6 | 186.9 | 45 → 44.8 | 7855 → 7414 | 11191 → 11559 | 89.6, 111.1 | 16.9 | 100 | 0 |
| A1.5 | messages: 3,000 traced statements in one script, then 20,000 untraced | 53.7 | 1380.8 → 981.6 | 136.6 | 174.6 → 108.2 | 13522 → 12005 | 15582 → 11549 | 138, 218.9 | 16.8 | 99.9 | 0 |
| A1.6 | every tab but one closed | 38.7 | 306 → 302.4 | 127.6 | 104.6 → 104.5 | 6611 → 6611 | 1627 → 1627 | 60.1, 194.6 | 17 | 99.9 | 0 |
| A2.1 | 20 new tabs, 3 runs each of the 1M-row table at the default row limit | 18.2 | 617.3 → 537.3 | 198.4 | 126.1 → 109.9 | 10573 → 8946 | 12364 → 8085 | 68.5, 84.1 | 16.8 | 34 | 0 |
| A2.2 | every tab shown, twice | 4.0 | 613.7 → 551.3 | 202.2 | 157.3 → 110.2 | 15018 → 10292 | 12951 → 8026 | 171.8, 171.8 | 17.1 | 49.9 | 0 |
| A2.3 | a script of 12,000 lines: 150 keys typed in its middle, a list opened after each word | 19.5 | 668.9 → 554.8 | 151.3 | 137.6 → 111 | 13716 → 10307 | 8905 → 8333 | 128.2, 201.1 | 16.9 | 49.9 | 0 |
| A2.4 | 8 whole reads of 1,000,000 rows at once, typing meanwhile, all cancelled | 10.8 | 917.9 → 964.6 | 184.9 | 108.7 → 106.8 | 11897 → 10946 | 12943 → 11799 | 114.6, 128.1 | 16.9 | 116.6 | 1 |
| A2.5 | messages: 3,000 traced statements in one script, then 20,000 untraced | 54.8 | 1470.1 → 1098.7 | 138.9 | 374.3 → 180.7 | 17047 → 15530 | 31282 → 11804 | 147.2, 215.7 | 16.8 | 83.4 | 0 |
| A2.6 | every tab but one closed | 38.9 | 344.7 → 340.4 | 127.1 | 112.3 → 112.2 | 7053 → 7053 | 1724 → 1724 | 58.3, 204.4 | 17 | 99.9 | 0 |
| A3.1 | 20 new tabs, 3 runs each of the 1M-row table at the default row limit | 17.9 | 630 → 560.2 | 217.5 | 132 → 111.1 | 11607 → 9271 | 12824 → 8140 | 80.8, 86.2 | 16.8 | 34.3 | 0 |
| A3.2 | every tab shown, twice | 4.1 | 641.8 → 574.2 | 207.5 | 157.3 → 111.4 | 15342 → 10617 | 13005 → 8081 | 166.6, 166.6 | 16.9 | 50.2 | 0 |
| A3.3 | a script of 12,000 lines: 150 keys typed in its middle, a list opened after each word | 19.4 | 671.7 → 577.7 | 144.8 | 136.9 → 111.9 | 12322 → 10632 | 8986 → 8388 | 138.9, 195.3 | 16.9 | 50 | 0 |
| A3.4 | 8 whole reads of 1,000,000 rows at once, typing meanwhile, all cancelled | 10.5 | 913.7 → 970.9 | 181 | 105.7 → 107.2 | 12514 → 11274 | 12991 → 11912 | 117, 122.4 | 16.9 | 99.8 | 0 |
| A3.5 | messages: 3,000 traced statements in one script, then 20,000 untraced | 54.9 | 1573.8 → 1113.4 | 137.6 | 212 → 182.4 | 15855 → 15855 | 12542 → 11859 | 157.2, 228.4 | 16.8 | 100 | 0 |
| A3.6 | every tab but one closed | 39.1 | 361.3 → 354.9 | 127.9 | 114 → 113.9 | 7378 → 7378 | 1779 → 1779 | 59.4, 193.7 | 17 | 116.6 | 1 |
| B1 | no row limit: the 1,000,000 rows whole, twice, then 300 frames of scrolling | 18.5 | 555.1 → 488.3 | 116.9 | 117.4 → 108.2 | 5972 → 6076 | 2623 → 2114 | 77.2, 78 | 16.9 | 33.4 | 0 |
| B2 | that tab closed, 30 s idle | 30.4 | 415.2 → 412.8 | 140.5 | 107.8 → 107.8 | 7470 → 7470 | 1803 → 1803 | 59, 176.3 | 17 | 66.7 | 0 |
| C1 | the node stops answering in the middle of a read (docker pause): Cancel, a second run, then it answers again | 6.8 | 458.4 → 349.7 | 146.7 | 111.4 → 107.3 | 8238 → 6060 | 3149 → 2077 | 74.4, 83.8 | 17.1 | 33.4 | 0 |
| C2 | 20 quick runs, each cancelled at once, and one more | 3.6 | 387.9 → 344.2 | 184.2 | 112.3 → 107.4 | 8356 → 6060 | 7120 → 2077 | 73.7, 74.9 | 16.8 | 17.1 | 0 |
| D1 | tiny rows, then 100 rows of 1 MB in one partition, at the default row limit, twice | 129.4 | 375.4 → 252.8 | 130.5 | 112.8 → 41.8 | 8072 → 2773 | 2298 → 1590 | 225.6, 455.6 | 17 | 150 | 1 |
| D2 | 40 rows of a 4 MB blob: one tab, then 4 at once; closed, 60 s idle | 70.1 | 251.2 → 240.1 | 128.6 | 35.6 → 35.3 | 3081 → 2773 | 1590 → 1590 | 180.1, 548.9 | 17 | 50 | 0 |
| D3 | 4 tabs with 60 rows of a 1 MB blob each, 30 s idle, then closed, 60 s idle | 95.1 | 260.2 → 240.9 | 130.5 | 37 → 35.4 | 3450 → 2773 | 2147 → 1590 | 118.5, 423.2 | 17 | 50 | 0 |
| D4 | typing inside one batch of 12,000 INSERTs, then below a quote and a comment that nothing closes | 31.4 | 436.7 → 277.8 | 156.4 | 90 → 48.7 | 11795 → 4236 | 2666 → 1562 | 228.6, 314.7 | 17 | 49.9 | 0 |
| D5 | tracing on every run while 4 tabs read 1,000,000 rows | 12.4 | 633.2 → 337.2 | 211.8 | 62.2 → 39.3 | 9480 → 3133 | 11647 → 1641 | 75, 228.2 | 16.9 | 66.6 | 0 |
| D6 | 3 runs of 20,000 statements with a result set each, then 20,000 INSERTs | 335.2 | 532.3 → 414.3 | 128.3 | 121.9 → 119.4 | 5557 → 5472 | 1776 → 1776 | 51.1, 238.4 | 16.8 | 83.2 | 0 |
| D7 | 12 tabs read 1,000,000 rows with 8 connections: cancelled and started again in any order for 60 s, a 13th tab runs short queries | 92.2 | 1263.1 → 349.3 | 197.2 | 73.2 → 38.7 | 9379 → 3039 | 9122 → 1634 | 84.7, 246 | 16.8 | 116.9 | 2 |
| D8 | a script of 5,000 SELECTs with a parameter against the same with a literal | 13.4 | 513.5 → 395.4 | 164.7 | 104.6 → 63 | 16054 → 7877 | 28446 → 11254 | 94.4, 94.4 | 16.8 | 33.4 | 0 |
| D9 | 200 ALTER TABLE, one a run, while another tab types in a long script | 155.0 | 469.1 → 362.4 | 134.4 | 69.2 → 43.1 | 12907 → 3085 | 4753 → 1922 | 61.9, 94.4 | 17 | 36.1 | 0 |
| D10 | 40 tabs with a keyspace of their own each, twice round, a name typed in each | 98.6 | 447.2 → 346.1 | 161.2 | 49.5 → 40.2 | 6406 → 3057 | 6779 → 1636 | 66.9, 74 | 17 | 66.6 | 0 |
| D11 | 10 rows with a list of 1,000,000 numbers each: cancelled after 200 ms, then whole | 34.8 | 287.4 → 280.6 | 129 | 39.8 → 39.7 | 3088 → 2967 | 1625 → 1625 | 105.9, 243.9 | 17 | 26.1 | 0 |
| D12 | a partition with 45,000 deleted rows read 20 times | 3.8 | 314.1 → 282 | 226 | 42.9 → 39.7 | 5953 → 3061 | 8830 → 1884 | 116.4, 116.5 | 16.9 | 50.1 | 0 |
| Z | everything closed, 20 s idle | 40.0 | 284.6 → 281.1 | 126.7 | 39.8 → 39.7 | 3061 → 3061 | 1884 → 1884 | 42.6, 116.4 | 17 | 40.3 | 0 |

Peaks: the service 548.9 MB (D2; between two samples 576.7 MB), the page's process 1,573.8 MB (A3.5), the GPU process 234.7 MB (D10). Page errors: 0.

What the stages measured:

| Stage | Measured |
|---|---|
| A*.1 | 60 runs a cycle: median 237 / 213 / 214 ms from key to end, p95 307 / 301 / 278 ms. No growth over the cycles |
| A*.3 | A key in the 12,000-line script: p95 26.9 / 23.0 / 20.3 ms, worst 55.6 ms. Suggestions from the service: p95 121 / 67 / 95 ms |
| A*.4 | 24 cancels of whole reads: 74 to 140 ms. Typing meanwhile: p95 33.7 to 35.1 ms |
| A*.5 | 3,000 traced statements 8.2 to 9.2 s, 20,000 plain ones 43.2 to 45.1 s |
| B1 | 1,000,000 rows whole: 3.69 and 3.66 s; the service peaks at 78 MB |
| C1, C2 | Node paused: Cancel after 34 ms, while connecting 21 ms; the next run 30 ms. 20 quick runs: 19 cancelled, 1 had ended |
| D1 | 10,000 tiny rows and 100 of 1 MB: 2.0 s. The first of the two runs took 65.1 s, of which the node spent 61.7 s in two garbage collections (its log). The node also logged a dropped read, and the run still ended without an error |
| D4 | One batch of 12,000 INSERTs: a key p95 at most 30.9 ms, suggestions p95 at most 197 ms, over the 150 ms the attacker had set. Row #5 of §14 (600 tables, p95 at most 150 ms) holds |
| D5 | With tracing p95 29 ms, without 137 ms (the plain runs came while the four big reads started) |
| D6 | 20,000 statements that each bring a warning: 93.6 / 92.7 / 96.1 s; 20,000 INSERTs 21.4 s. No frame over 100 ms |
| D7 | Cancel at most 243 ms; a short query waited 36.0 s for one of 8 connections (P6) |
| D8 | 5,000 SELECTs 9.4 s. The script with a parameter asked for it, and its run was not timed |
| D9 | 200 ALTER TABLE: until the names are fresh p50 350 ms, p95 679 ms; typing beside it p95 at most 18.7 ms |
| D10 | 40 keyspaces: a key p95 at most 11.9 ms, suggestions p95 6.3 ms |
| D11 | Lists of 1,000,000 numbers: Cancel after 21 ms, the whole result 4.1 s. In the repeat on `2b94481` 30.4 s, with a garbage collection of 26.6 s in the node's log |
| D12 | A partition with 45,000 deleted rows: median 114 ms; the server's warning is shown |

## 4. Findings

### P1. A script with thousands of result sets held the window (every engine; fixed)

- **Evidence.** 10,000 one-row SELECTs took 142.3 s, with 714 frames over 100 ms. 20,000 did not end within 280 s, and the stages after them failed too.
- **Root cause.** A CPU profile, not reading: each `query.resultSet` changed the run's view, and each change drew every chip of the ledger again (`panelKit.tsx`,
  `Chips`) and copied the run's records of every set (`actions.ts`). The work grew with the square of the number of sets.
- **Who hits it.** Anyone who runs a long script of SELECTs. It is older than Cassandra.
- **Fix.** `bfc7a58`, `b066cdd`, `7ced5fa`: at most 200 of more than 500 chips are drawn, and after the first 100 sets the rest are applied together every 250 ms, with the messages
  and edit verdicts that belong to them.
- **Guard.** `panelKit.test.tsx` (at most 200 chips of 20,000), `actions.test.ts` (one change of the view per 250 ms), §14 `37sets`.

### P2. A page of large rows ended a small node or ran into its time limit (Cassandra; fixed as far as a client can)

- **Evidence.** 5,000 rows a page is a good size for small rows. With rows of 1 MB the read failed after 33 s. 200 such rows in one partition ended the node: a pause of 30.6 s, then `OutOfMemoryError`.
- **Root cause.** The node builds a whole page in its heap before it answers (`CassandraDataReader`, page growth from 10 to 5,000 rows).
- **Fix.** `72443de`: a page that ends in a read time-out or a read failure is asked for once more with a fiftieth of the rows, and the pages stay below the size that failed. The run says so.
- **Guard.** `CassandraRunTests.A_page_the_server_gives_up_on_is_asked_for_again_with_fewer_rows`.
- **Left.** A node that ends from its first large page cannot be saved by the client. It is a documented limit (OPEN-ITEMS).

### P3. The service kept the memory of large results after their tabs were closed (every engine; fixed)

- **Evidence.** Four results of 60 cells of 1 MB, all tabs closed, 60 s idle: 336 MB, of which 35 MB were alive (heap dump). It stayed so until the next work.
- **Root cause.** A run keeps the full value of each cut cell for the cell viewer, up to 64 MB a run and 256 MB in all (`TruncatedCellStore`). Closing the tab lets go of them
  but allocates nothing, and the idle clean-up (`IdleMemoryTrim`) only started after work that allocates.
- **Fix.** `99855b8`: what was let go counts as activity and as growth. The same steps: 74 MB, 10 s after the close.
- **Guard.** `IdleMemoryTrimTests.Kept_values_let_go_while_idle_are_given_back_too`, `The_budget_of_kept_cells_says_what_it_let_go`.

### P4. An idle connection held its largest page (Cassandra; fixed)

- **Evidence.** 430 MB after one page of 100 MB in the quick runs. After the first fix, the final session still held 226 MB after D1. The same two runs in a fresh service: 316 MB, and the heap showed two arrays of 100 MB, one for each connection.
- **Root cause.** Two of them. Growing buffers went back to the shared pool of arrays whatever their size. And a socket keeps the memory of its last read until the next one, so an
  idle connection kept the page it had read last (`CassandraFrames.cs`).
- **Who hits it.** Anyone who reads rows of a megabyte: up to 8 connections, each with its last page.
- **Fix.** `a307b0a`: buffers over 8 MB are not kept. `2b94481`: the last bytes of such a frame are read through the small buffer of its header.
- **Guard.** `CassandraFrameTests.A_buffer_far_larger_than_a_page_goes_with_its_frame`, `An_idle_socket_does_not_hold_the_buffer_of_its_last_frame` (a real socket; failed before), `A_large_frame_is_read_to_its_last_byte_wherever_its_buffer_ends`.

### P5. The closed Diagnostics section of Messages held a line for every result set (every engine; fixed)

- **Evidence.** After 20,000 statements the page kept 227,000 elements, also after every other tab was closed.
- **Root cause.** `MessagesPanel.tsx` drew the section's lines although it was closed; its neighbours had stopped doing that in an earlier fix.
- **Fix.** `7ced5fa`. The same stages: 5,930 elements, and 272 MB instead of 372 MB for the page. **Guard.** `MessagesPanel.test.tsx`.

### P6. A short query waits when eight long reads hold the connections (every engine; as designed)

- **Evidence.** 12 tabs read 1,000,000 rows each, and a short query in a 13th tab waited up to 36.0 s.
- **Cause.** A connection opens at most 8 sessions to its server (`Pool.cs`), which protects the server. The tab says "Queued — waiting for a free connection", and Cancel works while it waits.
- **No change.** Cancelling one of the reads lets the query run.

## 5. What is fine

- **Memory over the cycles.** After all tabs but one are closed: the service 60.1 / 58.3 / 59.4 MB, the page 302 / 340 / 355 MB. The page's growth slows, and at the end of the session it stands at 281 MB.
- **Cancel** at every moment that was tried, also with a node that says nothing.
- **Reading a million rows** costs the service 78 MB at its peak: pages are given on, not collected.
- **Typing** in the script of 12,000 lines: 56 ms for the worst key. Beside eight whole reads: p95 35 ms.
- **Connections.** With 12 readers, and 10 s after them, the node counts 10 client connections, the test's own question among them.
- **Prepared statements** on the node did not grow by the runs (2,482 before and after the 60 s of D7).

## 6. Recommended order

All findings that a client can fix are fixed. Of what is open, in this order: errors and plans that come one per statement by the thousand, notebook cells
with thousands of result sets, the Stacked layout with thousands of sets. All three are in [OPEN-ITEMS](../OPEN-ITEMS.md).

## 7. Limits of this run

- One laptop, one node, and Chrome instead of the app's own web view. The node shares the processor with everything else, so its share is inside every time.
- 200 rows of 1 MB in one partition were measured in the quick runs only, as they end the node.
- The session covers Cassandra. For the other engines, the changed shared code is covered by their tests and by the file engines' benchmark (§2).
- SQL Server's errors by the thousand and the Stacked layout were not measured.

## 8. After the fixes (2026-12-25)

| Finding | Before | After | Commit |
|---|---|---|---|
| P1: 10,000 one-row SELECTs | 142.3 s, 714 frames over 100 ms | 25.6 s, 1 frame | `bfc7a58` |
| P1: 20,000 SELECTs that each bring a warning | 169 to 192 s, 1,170 frames in the stage | 93 to 96 s, 0 frames | `b066cdd` |
| P2: a page of large rows | Read failed after 33 s | Asked for again with fewer rows; the run ends with its rows | `72443de` |
| P3: four closed results of 60 cells of 1 MB | 336 MB, for as long as nothing else is done | 74 MB after 10 s | `99855b8` |
| P4: two runs of 100 rows of 1 MB, one tab still open | 430 MB (a quick run, before both fixes), 316 MB (after the first) | 122 MB, of which 64 MB are the open result's cells | `a307b0a`, `2b94481` |
| P5: Messages after 20,000 statements | 227,000 elements in the page | 5,930 in the same stages; 6,611 to 7,378 in the final session | `7ced5fa` |

The result panel's part was reviewed in three rounds by reviewers who had not seen the code. They found, among others, that chips which were not applied yet jumped to the
front of the ledger, and that messages between the result sets brought the old cost back. Both are fixed with tests. The last round found nothing important.
