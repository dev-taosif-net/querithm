# Security audit: Apache Cassandra (Phase D8, slice S10)

**Question asked.** Can a hostile Cassandra server, someone on the network, a hostile schema or a typing slip get a secret
out of Querithm, run a statement nobody asked for, or take the background service down? The answer decides whether Cassandra
may be shown to users ([plan](../plans/cassandra.md), decision O6).

**Short answer.** Not any more, as far as this audit saw. It found five High, seven Medium and seven Low problems. All High and Medium
ones and three of the Low ones are fixed, each with a test that failed before. The worst ones:

1. **High, S1.** A function body with `$$` in it left its text and ran as a statement of its own when someone opened
   *Modify* and pressed Run. A silent `GRANT` was shown on both real nodes.
2. **High, S2 and S3.** A server could take 432 to 704 MB of the background service's memory with one answer to the explorer.
3. **High, S4.** A run that read one very wide row went on for 12.8 s after Cancel. Every engine.
4. **High, S5.** An error text of 2 MB held the background service for 28.7 s, because the log scrubber's time grew with the
   square of its length. Every engine.
5. **Medium, S6.** `INSERT INTO users (name, password) VALUES (…)` stayed in the query history with the password. All ten engines.

Four Low findings stay open. All four are older than Cassandra and concern every engine (S16 to S19).

**Scope.** `dev` at 1c67633, plus slices S5 to S9 as they were merged; fixes on `cassandra/s10-hardening` up to 890366b.
Laptop with Windows 11, 12 logical CPUs, 23.6 GB of RAM. Real nodes: the fixture's Cassandra 5.0.9 (TLS) and 4.1.12, and its
SSH server. Hostile servers: programs written for this audit. No other server was touched. This is the first audit of
Cassandra; the last audit of the whole product was on 2026-11-05.

## 1. How it was tested

A reviewer wrote the threat model from the code alone, before any probe. The attackers it names:

| Attacker | Wants |
|---|---|
| The server itself (taken over, or a wrong address) | The password, the memory and time of the background service, statements run in another tab |
| Someone between Querithm and the server | The password, a downgrade to plain text, a forged certificate |
| Someone who can create objects on the server | A name or a body that runs when another user opens a script |
| Someone who reads the disk or the log later | Passwords in the history, the store, traces or logs |
| The user's own slip | A destructive statement that runs without a question |

Five testers then attacked one surface each:

| Tester | Surface | Probes |
|---|---|---|
| Secrets | History, store, log, traces, saved profiles, errors | 526,857 generated statements, plus the files of a real run |
| Scripts and webview | Names, bodies, comments and values from the server in scripts, explorer, hover, export | Both real nodes, plus the browser build |
| Network | TLS versions, certificates, names, sign-in, pasted addresses, SSH tunnel | About 250 cases |
| Guard | Destructive statements that are not asked about | About 473,000 texts, and 525,000 statement parts sent to both nodes |
| Hostile server | Memory, time and state after damaged, silent and very large answers | 630 odd answers, about 7,500 damaged conversations, every step of a connection stopped or sent byte by byte |

## 2. Baseline

| Check | Result |
|---|---|
| Security suite before the audit (1c67633) | 1,864 passed, 0 failed, 4 skipped |
| `gitleaks` | Clean. Three made-up passwords of the error tests are on its list of known fakes |
| `pnpm audit --prod` | No known vulnerability |
| `dotnet list sidecar package --vulnerable --include-transitive` | No vulnerable package |
| `cargo audit` | Green in CI (job `audit`, run 51628230171); not installed on the laptop |
| New packages for Cassandra | None: the client is Querithm's own |

## 3. The rules of ARCHITECTURE §13

| Rule | Verdict | Evidence |
|---|---|---|
| 1 Secrets only in the keyring | Findings S6 to S9, S13, S14; holds after the fixes | The connection's own password was in no file. `SecretRedactionTests`, `CassandraSecurityTests`, `SecretAtRestMatrixTests` |
| 2 TLS on by default | Holds | Never plain text by itself, no certificate fetched from an address the server names. `CassandraConnectionTests`, `ProviderTlsHardeningTests`. What §13.2 does not say: §8 below |
| 3 Kinds of sign-in | Holds | Client certificates, Kerberos and SigV4 are refused with the reason. `CassandraRefusalTests` |
| 4 The socket is authenticated | Holds, not changed by Cassandra | `PentestLocalChannelTests`. Tunnel: S18, S19 |
| 5, 6 Webview and Tauri rights | Hold, not changed by Cassandra | `WebviewBoundarySecurityTests`, `PentestWebviewSpoofTests` |
| 7 Destructive and production guards | Finding S1; holds after the fix | 0 destructive statements ran without a question. Deleting a whole partition by `=` is not asked about, which is decision O3 |
| 8 Timeouts | Holds | Silence and one byte a time at every step of a connection ended in the limit |
| 9 Resources are given back | Findings S2 to S4, S10 to S12, S15; holds after the fixes | `CassandraSecurityTests`, `CancelRecoveryTests` |
| 10, 11 Updates and licences | Hold, not changed by Cassandra | CI jobs `audit` and `release-smoke` |
| 12 DuckDB's files | Not touched by Cassandra | `DuckDbSecurityTests` |
| 13 Editor input is bounded | Holds | 100,000 tables in the completion list. `LanguageRpcBoundsTests` |

## 4. Findings

### High

**S1. A function body could leave its quotes.** *Attacker: someone who may create a function.* Cassandra's `DESCRIBE` writes a
body between `$$` and `$$` as it is. A body that holds `$$; GRANT … ; …` ends there, and the rest reads as statements. *Modify*,
*Script as CREATE* and *Script as DROP and CREATE* put that text into a tab, and Run ran it with the rights of whoever opened it.
On a session that is not marked as Production nothing asked. The same held for the definition of a materialized view and an
aggregate's start value. Where: `CassandraMetadata.cs`. Cassandra only. *Fix:* quote such a body again as `'…'`; refuse a text
that still reads as more than one statement.

**S2. The catalog's limit did not count the text it became.** *Attacker: the server.* The limit of 256 MB looked at the bytes on
the wire. A nested value can stand for far more: 207 KB became 432 to 604 MB. Where: `CassandraCatalog.cs`. *Fix:* count the text.

**S3. Very small rows cost far more than their bytes.** *Attacker: the server.* One million empty rows took 704 MB, and 3.6 million
keyspaces 616 MB. Where: `CassandraCatalog.cs`, `CassandraReplies.cs`. *Fix:* a fixed cost for each row and cell.

**S4. A very wide row did not hear Cancel.** *Attacker: the server, or just a wide table.* A row was copied in one piece, so a run
ended 12.8 s after Cancel, and the size of a row had no limit. Where: `ArrowEncoder.cs`. Every engine.
*Fix:* look for Cancel between cells, and a limit of 64 MB for one row, with a warning.

**S5. The log scrubber's time grew with the square of the text.** *Attacker: the server.* Every server error passes through it, and it
asked for each value whether the text holds a `%`. A reply of 2 MB took 28.7 s. Where: `LogScrubber.cs`. Every engine. *Fix:* ask
once, find all values in one pass, and read one million characters at most.

### Medium

**S6. A password in an INSERT stayed in the history.** `INSERT INTO users (name, password) VALUES ('ann', 'x')` was kept as typed. All
ten engines. Where: `SecretRedaction.cs`. *Fix:* mask by the column's name, in every form of INSERT.

**S7. A kept error quoted the secret.** The history masks the statement, but not a secret that the server's error repeats.
All ten engines. Where: `ExecutionService.AddHistory`.

**S8. Tracing sent secrets to the server's trace table.** The server keeps a traced statement for a day in a table that other roles may
read. `salted_hash`, a password without quotes or in `"…"`, `, PASSWORD =` and `IDENTIFIED BY` were not seen. Where: `CqlRedaction.cs`.

**S9. A pasted address was saved with its password.** `cassandra://user:password@host` typed as the host went into `store.db` in plain
text. Every server engine. Where: `ProfileRules.cs`, `CassandraConnections.cs`. *Fix:* refuse a host with `://`, `//` or `@`.

**S10. Querithm's own errors had no length.** They quote names and types that the server sent, however long. Where: `CassandraValues.cs`.

**S11. Three more loops with the square of their input.** Up to 25 s, for example with 5,000 functions of one name. Where: `CassandraMetadata.cs`,
`CassandraCatalog.cs`.

**S12. Names had no length.** One table name could be millions of characters long, and it reaches the explorer, the completion list and
the store. Where: `CassandraFrames.cs`.

### Low

**S13.** A server that repeats the sign-in password in an error got it into the history. **S14.** A password in the JSON of a role's `OPTIONS`,
or in typographic quotes, was kept. **S15.** Querithm's small questions of its own (version, schema agreement) accepted answers of 200 MB.

**S16, open.** Invisible and right-to-left characters in a name are shown as they are in the explorer, the completion list, the hover and
the tab title, so one name can look like another. Every engine, older than Cassandra.

**S17, open.** A cell that begins with `=`, `+`, `-` or `@` is exported to CSV and TSV as it is. A spreadsheet may run it as a formula.
Every engine, older than Cassandra (`src/results/export.worker.ts`).

**S18, open.** An SSH tunnel stays up after its last tab closed, until Disconnect, a change of the profile or the end of Querithm
(`SshTunnelManager.Close`). Every engine with SSH.

**S19, open.** One lock covers the opening of all tunnels. An SSH server that does not answer makes the tunnel of another profile wait: 2.1 s
became 16.9 s (`SshTunnelManager.cs`). Every engine with SSH.

## 5. Earlier findings

The findings of the audit of 2026-11-05 have their tests in the Security suite (`Pentest*Tests`). The suite is green. No probe of that audit
was run again by hand.

## 6. What held

- The connection's password was in no file, no log line and no error of a whole session, on both nodes.
- Encryption: no answer of a server or of someone in the middle led to plain text. Wrong name, wrong authority, expired and
  self-signed certificates were refused under Verify full. An unknown way to sign in was refused before the password was sent.
- 0 of about 525,000 statement parts ran something destructive without a question that decision O3 asks for.
- Names, comments and values of the server did not become HTML, and a name was always quoted in a generated script.
- About 7,500 damaged conversations and 630 odd answers ended in one plain error. The background service went on working.
- Paging states, warnings, compression, stream numbers and versions a server may choose are bounded or refused.
- 32 MB of type names cost the client 90 MB before the answer is refused, and 65 MB cost 155 MB.

Looked at and accepted: a server can send events without end, empty pages without end and "not prepared" answers. Only a hostile
server does this, it costs a run that Cancel and the time limit end.

## 7. Recommended order

S1 first, since it runs statements; then S2 to S5; then what stays on the disk (S6 to S9, S13, S14); then S10 to S12 and S15. S17 before S16 among the
open ones: a formula in an exported file does more harm than a name that looks odd.

## 8. Limits

- One test of limited length. It proves the findings, not that there are no others.
- Real WebView2 and the real keyrings of macOS and Linux were not used, only the browser build and Windows.
- ScyllaDB, Amazon Keyspaces, Astra and DataStax were not tested.
- Things the network tester saw that need a decision rather than a fix; each has its line in [OPEN-ITEMS](../OPEN-ITEMS.md):
  *Verify CA* without a CA file accepts a certificate of any public authority for any name; a certificate that was revoked is accepted, and §13.2 does
  not say so; certificates with SHA-1 or a 1,024-bit key are accepted; a name such as `bücher.test` is refused under Verify full.

## 9. After the fixes (2026-12-25)

| Finding | State | Before → after | Test that guards it |
|---|---|---|---|
| S1 | Fixed | Statement ran on both nodes → text stays one statement, or is refused | `A_body_that_holds_the_quotes_of_a_body_stays_one_statement`, `A_text_of_the_server_that_reads_as_two_statements_is_refused`, on real nodes `A_function_whose_body_holds_dollars_is_scripted_as_one_statement` |
| S2 | Fixed | 432–604 MB → refused at 256 MB of text | `A_catalog_is_measured_by_the_text_it_is_shown_as` |
| S3 | Fixed | 704 MB → refused at 163 MB after 0.4 s; 616 MB → 225 MB | `A_catalog_of_very_small_rows_is_given_up` |
| S4 | Fixed | 12.8 s after Cancel → 0.01 s | `One_wide_row_has_a_size_and_ends_with_a_Cancel`, `The_size_of_a_row_holds_for_every_kind_of_cell` |
| S5 | Fixed | 28.7 s → 0.04 s | `Thousands_of_values_are_masked_in_one_pass`, `A_long_text_takes_no_longer_than_its_length`, `A_message_of_many_million_characters_…` |
| S6, S7, S13, S14 | Fixed | Kept → `<redacted>` | `SecretRedactionTests`, each case on ten engines |
| S8 | Fixed | Traced → not traced | `A_password_that_a_CQL_statement_gives_wrongly_is_masked`, `CassandraTraceTests` |
| S9 | Fixed | Saved → refused | `ProfileModelTests`, `CassandraConnectionTests` |
| S10, S12, S15 | Fixed | No limit → 1,000 characters for a name, 1 MB for an answer to Querithm's own question | `An_error_of_Querithms_own_has_a_length`, `A_name_in_the_catalog_has_a_length`, `An_answer_to_Querithms_own_question_has_a_size` |
| S11 | Fixed | Up to 25 s → 0.13, 0.08 and 0.02 s | `Thousands_of_routines_of_one_name_are_read_in_one_pass`, `What_is_listed_twice_is_there_once` |
| S16 to S19 | Open | – | Entries in [OPEN-ITEMS](../OPEN-ITEMS.md) |

**Review.** Three rounds, each by a reviewer who had not seen the code before. Nearly all findings were in the masking of kept texts, which
the fix of S6 had made much larger:

- Round 1 found values that stayed readable next to `+`, in a UNION, in a call or in JSON, and lists that were read again for every line.
- Round 2 found 12 points. The worst: a text that ended in `password = ""` threw, and the history lost the entry.
- Round 3 found four forms that the changes of round 2 had made readable again, such as `VALUES (1, (SELECT MD5('x')))`.

All important findings are fixed, each with a test that failed before. There was no fourth round. Instead, the masking before the reviews and the last one read the same
16 million random texts on all ten engines. The last one leaves no secret of a real statement readable that the first one masked. What it no longer masks is
plain values behind another condition (`@pwd … AND name = 'ann'`), and strings in texts that are no SQL.

**Checks.** Run on this laptop, each on the commit named:

- The sidecar's tests of every touched suite at `890366b`: 5,904 passed, 0 failed, 385 skipped (they need servers or a switch).
- On the real 5.0.9 and 4.1.12: 78 passed, 0 failed, 6 skipped (the three-node cluster, which CI ran: 6 passed).
- The fixes against the old code: 11 of 38 hostile-server tests, 84 tests of round 1 and 33 of round 2 failed there, and all pass now.
- The wide-row limit on a real SQL Server: 10 of 10.
- `pnpm audit --prod` and `dotnet list sidecar package --vulnerable --include-transitive`: nothing found. `cargo audit`: no finding, in CI run 51628230171.
- gitleaks with the project's rules, as CI runs it: 850 commits and the whole tree, no leak.
