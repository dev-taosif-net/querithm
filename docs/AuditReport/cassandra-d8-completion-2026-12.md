# Cassandra (Phase D8): the plan against the code

**Date:** 2026-12-25. **Read at:** `dev`, commit `8715625`; the rows were first read at `57d003a` (2026-12-24) and the open ones again now.
**Plan:** `docs/plans/cassandra.md`. **How:** each requirement of the plan was looked up in the code, and the assertion of its test was read.
**The last full run on the laptop:** on 2026-12-25, before the last wording fixes in the tests of `f42b563`: `tsc` clean, 12,628 Vitest tests passed and 1 skipped, 13,567 sidecar tests passed, 0 failed and 761 skipped (they need servers, which CI starts, or a switch). `2b33177` after it changes one ClickHouse test, which only CI ran.
**CI:** run [51764765695](https://github.com/dev-taosif-net/querithm/actions/runs/51764765695) at `2b33177`: all 12 jobs green (13,715 tests in the job with the other engines' servers, 860 of Cassandra on 4.1 and 5.0, 13,570 sidecar and 12,628 Vitest tests on each of four systems; 0 failed). The three-node cluster last ran in [51713054578](https://github.com/dev-taosif-net/querithm/actions/runs/51713054578) at `ed1c7f2`, 13 jobs green with 6 cluster tests; nothing it tests changed after that.

A row is **Done** when the code is there and a test asserts the requirement. For a document, a decision or a CI step, Done means that
the text or the step was read. A number in a row was measured; the row says where.

**Short paths**

| Short | Path |
|---|---|
| `P/` | `sidecar/Querithm.Providers.Cassandra/` |
| `I/` | `sidecar/Querithm.Intelligence.Cassandra/` |
| `T/` | `sidecar/Querithm.Tests/` |
| `TI/`, `TS/`, `TF/` | `T/Integration/`, `T/Security/`, `T/FileEngines/` |
| `W/` | `src/` |
| ARCH | `docs/ARCHITECTURE.md` |

In the Test column a name with a dot is suite and method. Vitest cases are named by file and title.
"Real servers" means 5.0.9 (TLS) and 4.1.12 (plain) of the fixture.

## Count

219 requirements, all Done. None is missing, and none waits for a later slice. Eleven rows were only partly done when the plan was first read
against the code: 17-1, 2-16, 12-6, 12-10, 14-7, 3-5, 12-8, 15-2, 5.2-11, 5.3-5 and 7-22. Each row now says what closed it.

**What stays open by decision:** the seven points of the plan's §16, the refused features and the limits that the tests of S10 found. Each has
an entry in [OPEN-ITEMS](../OPEN-ITEMS.md).

## Texts of the plan that were corrected

The code and its test were right in each row. The plan says the same since 2026-12-25.

| Where | The plan before | Code and test |
|---|---|---|
| §8, "Prefer" | There is no 'prefer TLS' for Cassandra: … (single quotes) | There is no "prefer TLS" for Cassandra: … (double quotes) |
| §8, client certificate | "Signing in with a client certificate is not available for Cassandra yet." | "Client certificate: signing in with a client certificate is not available for Cassandra yet." |
| §7, Select top | `SELECT * FROM ks.t LIMIT 100;` on one line | The same words on three lines |
| §6, completion | "no scattered `dialect === "cql"` tests" | True for aliases, joins, subqueries, `UNION`, `HAVING` and `WITH` (one trait, read in `scanner.ts` and `complete.ts`). Tests of the dialect for other facts of the language stand in `lexer.ts`, `keywords.ts`, `complete.ts`, `alias.ts`, `recognise.ts`, `scanner.ts`, `sqlText.ts`, `statementTitle.ts`, `erdScope.ts`, `ResultGrid.tsx` and `objectActions.ts` |
| §5.1, files | 16 files | Two more: `CassandraCatalog.cs` (S5) and `CassandraTraces.cs` (S7) |
| §11, Vitest | `cassandraProfile` | `ProfileEditor.cassandra.test.tsx` |

## The nine gaps of the earlier check (G1–G9)

All nine are closed. Eight were closed in the branch `cassandra/gaps` (merge `dc87d5d`); its commit is named where one commit did it.

| Gap | Code | Test | Status |
|---|---|---|---|
| G1. Tokenizer parity on real 5.0 and 4.1 | `T/cql-probes.json` (177 texts) | `CqlProbesIntegrationTests.The_tokenizer_reads_every_probe_as_the_server_does` (`fdcce37`) | Done |
| G2. Nested values open as CQL literals, not as broken JSON | `W/results/viewers/detect.ts`, `CellViewerPanel.tsx` | `detect.test.ts`, `CellViewerPanel.test.tsx` (`cf14255`, `7a9a8b4`) | Done |
| G3. A failed conditional batch | `P/CassandraDataReader.cs` | `CassandraConnectionTests.A_conditional_batch_that_was_not_applied_shows_every_row_of_its_answer`; real servers: `CassandraClientTests.A_failed_conditional_batch_answers_with_the_rows_its_conditions_look_at` (`fdcce37`). The plan's sentence was corrected: one row for each existing row that the conditions look at | Done |
| G4. "The statement had already run when it was cancelled: …" as a literal | `P/CassandraErrors.cs` | `CassandraFailureTests.The_texts_are_the_plans` | Done |
| G5. Astra text as a literal; ARCH said "refused in the sidecar" | `W/connections/ProfileEditor.tsx` | `ProfileEditor.cassandra.test.tsx` "shows the client certificate and the Astra bundle as unavailable, with the reason"; ARCH §16 "Cassandra lands hidden" now says that the dialog tells it | Done |
| G6. Require says that the password can be read | `W/app/engineNotes.ts` (`UNCHECKED_CERTIFICATE_NOTE`) | `profileEditor.tls-matrix.test.tsx`, `profileEditor.tls-recovery.test.tsx`, `W/store/__tests__/tlsCert.test.tsx` (`a0808ff`, `b08e95e`) | Done |
| G7. "choose another" also in the lost-connection error | `P/CassandraErrors.cs` (`OnlyThisNode`) | `CassandraFailureTests.Only_a_lost_connection_is_told_that_no_other_node_is_tried` (`4a8a8e6`) | Done |
| G8. `LargeSchemaModeTests` left Cassandra out | – | `TF/LargeSchemaModeTests.cs` lists the provider and asserts the key roles (`b698aa8`) | Done |
| G9. ARCH §12 on the consistency button and Tracing | ARCH §12, top bar row and the row-limit paragraph (`5a0e0e3`) | – (document) | Done |

## §2 What the first version does

The eight refusals of this section have the same words in the plan, in the sidecar and in the webview's copy
(`W/testing/engineToolCaps.ts`). `CassandraRefusalTests` holds them as literals.

| Requirement | Code | Test | Status |
|---|---|---|---|
| 2-1 Connect: one node, password or no sign-in, TLS with Verify full, SSH tunnel | `P/CassandraConnections.cs`, `P/CassandraTls.cs` | `CassandraConnectionTests.A_profile_becomes_settings`, `CassandraSecurityTests.Tls_is_on_and_checked_unless_the_profile_says_otherwise`, `CassandraTunnelTests` | Done |
| 2-2 Run CQL: paging, row limit, Cancel, batch, `USE`, parameters | `P/CassandraCommand.cs`, `P/CassandraDataReader.cs` | §5.3 below; real servers: `CassandraIntegrationTests.Scripts_conditions_batches_and_errors` | Done |
| 2-3 Every CQL type, lossless | `P/CassandraValues.cs` | `CassandraValueTests.Every_recorded_value_reads_shows_and_writes_as_measured`; real servers: `CassandraClientTests.Values_of_every_type_survive_the_round_trip` | Done |
| 2-4 Explorer and Script as: keyspaces, tables, views, types, functions, aggregates, indexes, virtual tables | `P/CassandraCatalog.cs`, `P/CassandraScripter.cs` | `CassandraMetadataTests.Every_kind_of_object_is_listed_with_what_belongs_to_it`, `CassandraMetadataTests.Every_kind_is_scripted_as_the_server_can_read_it_and_the_rest_says_why_not`; real servers: `CassandraMetadataIntegrationTests.The_servers_text_makes_every_object_again` | Done |
| 2-5 Completion and live checks with partition and clustering keys | `I/CqlCompletion.cs`, `I/CqlChecks.cs` | `CqlCompletionTests.The_key_decides_which_columns_come_and_in_what_order`, `CqlCheckTests.What_the_server_would_refuse` | Done |
| 2-6 Consistency as a profile option and per tab, tracing per tab | `P/CassandraConnections.cs`, `W/app/ConsistencyChip.tsx`, `W/results/MessagesPanel.tsx` | `CassandraRunTests.The_profiles_consistency_is_the_users_statements`, `ConsistencyChip.test.tsx`, `CassandraTraceTests.Every_level_a_run_may_ask_for_is_the_one_that_is_sent` | Done |
| 2-7 Transactions refused, exact text | `P/CassandraUnavailable.cs` | `CassandraRefusalTests.The_capabilities_give_every_reason`, `CassandraRefusalTests.The_sidecar_refuses_each_of_them_itself` | Done |
| 2-8 Query plan refused, exact text with S7's sentence on Tracing | `P/CassandraUnavailable.cs`, `W/app/runRefusal.ts` | As 2-7, and `Bars.test.tsx` "Cassandra is the engine without any plan" | Done |
| 2-9 Grid edit refused, exact text | `P/CassandraUnavailable.cs` | As 2-7 | Done |
| 2-10 Import refused, exact text | `P/CassandraUnavailable.cs` | As 2-7 | Done |
| 2-11 Schema compare refused, exact text | `P/CassandraUnavailable.cs` | As 2-7 | Done |
| 2-12 Data compare refused, exact text | `P/CassandraUnavailable.cs` | As 2-7 | Done |
| 2-13 Find usages and rename refused, exact text | `P/CassandraUnavailable.cs` | As 2-7 | Done |
| 2-14 Activity monitor refused, exact text | `P/CassandraUnavailable.cs` | As 2-7 | Done |
| 2-15 ScyllaDB, DataStax Enterprise, Astra DB, Amazon Keyspaces, Azure Cosmos DB open with a notice, once for a connection | `P/CassandraProduct.cs` | `CassandraConnectionTests.Another_product_is_named_and_an_old_cassandra_refused`, `CassandraRunTests.A_product_Querithm_is_not_tested_with_says_so_once_per_connection` | Done |
| 2-16 HCD opens with the same notice | `P/CassandraProduct.cs` has no rule for it: nothing documented says what HCD sends (looked up 2026-12-24) | – | Done as the plan now says: HCD opens as Apache Cassandra. OPEN-ITEMS has the entry |

## §3 Owner decisions

| Requirement | Code | Test | Status |
|---|---|---|---|
| 3-1 O1: own client if S0 passes its gate | `P/`; the reasons are in the plan's §4 D1 and §10 | – (decision) | Done |
| 3-2 O2: connect from 4.0; CI on 4.1 and 5.0 | `P/CassandraProduct.cs`; `ci.yml` (`--profile cassandra`) | `CassandraConnectionTests.Another_product_is_named_and_an_old_cassandra_refused` (literal "This server runs Cassandra 3.11.17. Querithm connects to Cassandra 4.0 and later.") | Done |
| 3-3 O3: only a `DELETE` whose text shows a range is destructive | `I/CqlClassifier.cs` | `CqlClassifierTests.What_a_statement_removes_is_a_finding` | Done |
| 3-4 O4: default `LOCAL_ONE` | `P/CassandraConnections.cs`, `W/connections/ProfileEditor.tsx` | `CassandraConnectionTests.A_profile_becomes_settings`; `ProfileEditor.cassandra.test.tsx` "the consistency level is LOCAL_ONE until another is chosen" | Done |
| 3-5 O5: stop and ask above 3 MiB of AppImage growth | CI run [51628230171](https://github.com/dev-taosif-net/querithm/actions/runs/51628230171) | Published sidecar: linux-x64 +0.20 MiB, win-x64 +0.51, osx-arm64 +0.20, osx-x64 +0.20 (limit 3 MiB). The AppImage itself is built for a release only; what it carries of the engine is this sidecar and the web page | Done |
| 3-6 O6: expose only after S10 | `EngineSetup.BehindFlag` is empty | `EngineRegistryTests`; the gate's table (12-12) | Done |

## §4 Design decisions

| Requirement | Code | Test | Status |
|---|---|---|---|
| 4-1 D1: own CQL v4 client, one connection = one socket, one request at a time; no protocol v5, no compression | `P/CassandraConnection.cs`, `P/CassandraFrames.cs` | `CassandraFrameTests.Every_recorded_request_is_written_the_same`, `CassandraFrameTests.Another_protocol_and_a_compressed_frame_are_refused_and_a_cut_frame_is_an_end`, `CassandraFailureTests.A_request_written_meanwhile_does_not_take_the_reply` | Done |
| 4-2 D2: only the profile's endpoint is dialled and signed in to | `P/CassandraConnection.cs`; ARCH §13 rule 4 | `CassandraSecurityTests.An_address_the_server_advertises_is_never_dialled`, `CassandraSecurityTests.An_address_inside_the_certificate_is_never_dialled`; three nodes: `CassandraClusterTests.A_node_that_dies_between_two_pages_leaves_the_rows_so_far_and_no_other_node_is_asked` | Done |
| 4-3 D3: a keyspace is database and schema | `P/CassandraProvider.cs` (`NamespaceModel.Databases`), `W/engines.ts` | `engines.test.ts` "Cassandra (Phase D8, hidden engine)" | Done |
| 4-4 D4: a tab without a keyspace never inherits one, also with a full pool and a queue | `sidecar/Querithm.Core/Sessions/Pool.cs`, `SessionManager.cs` | `PooledDatabaseTests` (Cassandra in seven of its theories), `CassandraKeyspaceTests.A_tab_without_a_keyspace_never_inherits_one`, `CassandraKeyspaceTests.A_full_pool_gives_a_tab_without_a_keyspace_a_new_connection`; real servers: `CassandraIntegrationTests.A_tab_without_a_keyspace_never_inherits_one` | Done |
| 4-5 D5: `USE` works and the keyspace outlives the socket | `P/CassandraConnection.cs` | `CassandraKeyspaceTests.USE_in_one_tab_never_moves_another`, `CassandraKeyspaceTests.A_USE_before_a_cancelled_read_still_counts`, `CassandraConnectionTests.The_keyspace_outlives_the_connection`; real servers: `CassandraIntegrationTests.USE_in_one_tab_never_moves_another` | Done |
| 4-6 D6: engine `Cassandra`, dialect `Cql`, both appended | `sidecar/Querithm.Contract/Core.cs` | `CockroachDbTests` (the last two members of each enum) | Done |
| 4-7 D7: never retry | `P/CassandraCommand.cs` | `CassandraFailureTests.A_servers_error_is_shown_and_the_statement_is_not_sent_again` (the server saw the write once). One exception that ran nothing: `CassandraFailureTests.A_statement_the_server_forgot_is_prepared_once_more` | Done |
| 4-8 D8: write timestamps come from the server | `P/CassandraFrames.cs` | `CassandraConnectionTests.Every_text_ends_its_line_carries_the_consistency_and_no_time_of_its_own` | Done |
| 4-9 D9: no sign-in is an empty user name; a server that asks gets the sign-in error | `P/CassandraConnections.cs`, `P/CassandraConnection.cs` | `CassandraRefusalTests.A_profile_is_refused_with_what_to_choose_instead`, `CassandraSecurityTests.The_password_is_sent_once_and_only_when_it_is_asked_for` | Done |

## §5.1 The new project

| Requirement | Code | Test | Status |
|---|---|---|---|
| 5.1-1 Every file of the table exists | `P/`: all of them, and also `CassandraCatalog.cs`, `CassandraTraces.cs` | The suites below | Done |
| 5.1-2 Requests: OPTIONS, STARTUP, AUTH_RESPONSE, QUERY, PREPARE, EXECUTE; a batch goes as text | `P/CassandraFrames.cs` | `CassandraFrameTests.Every_recorded_request_is_written_the_same` | Done |
| 5.1-3 Self-test in the trimmed build | `P/CassandraSelfTest.cs`, `sidecar/Querithm.Host/Program.cs` | `CassandraMetadataTests.The_self_test_opens_and_reads_every_value_family`; the marker `cassandra ok` in CI (row 12-6) | Done |

## §5.2 `IDbProvider` answers

| Requirement | Code | Test | Status |
|---|---|---|---|
| 5.2-1 `Traits`: port 9042, password only, server location, ordinal names | `P/CassandraProvider.cs` | `CassandraConnectionTests.A_profile_becomes_settings` (9042), `CassandraRefusalTests.A_profile_is_refused_with_what_to_choose_instead`, `IdentifierIdentityTests` ("Orders" and orders are two names) | Done |
| 5.2-2 `FeatureRefusal` is null only for `ChangeDatabase` | `P/CassandraProvider.cs` | `CassandraRefusalTests.The_capabilities_give_every_reason` | Done |
| 5.2-3 `Plans`, `DataEdit`, `Import`, `Transactions` refuse; `StateAsync` answers `None` | `P/CassandraUnavailable.cs` | `CassandraRefusalTests.The_refusing_services_throw_the_same_reason` | Done |
| 5.2-4 Connection strings with the DataStax driver's keys, a note for the other contact points, affinity only with `Contact Points` | `P/CassandraConnections.cs` | `CassandraConnectionTests.Connection_strings_are_read_and_written_with_the_drivers_keys`, `ConnectionStringPasteMatrixTests.Typical_cassandra_strings_are_cassandra_from_every_basis`, `ProviderTlsHardeningTests.Host_lists_are_named_in_full_and_sql_server_has_none` | Done |
| 5.2-5 `Trace`, `Debugger`, `Activity`, `SchemaCompare`, `DataCompare`, `References` are null | `P/CassandraProvider.cs` | `CassandraRefusalTests.The_refusing_services_throw_the_same_reason` | Done |
| 5.2-6 `ValidateProfile`: server location, one host, password, the TLS modes of §8 | `P/CassandraConnections.cs` | `CassandraRefusalTests.A_profile_is_refused_with_what_to_choose_instead`, `CassandraConnectionTests.A_profile_that_cannot_work_is_refused_with_the_reason` | Done |
| 5.2-7 `OpenAsync`: TLS, sign in, `system.local` once, then `USE`; under the token and the limit | `P/CassandraConnection.cs` | `CassandraConnectionTests.Open_signs_in_reads_the_server_once_and_uses_the_keyspace`, `CassandraFailureTests.A_server_that_never_answers_ends_the_open_at_its_limit_and_at_a_cancel` | Done |
| 5.2-8 `ChangeDatabaseAsync`, `CurrentDatabase`, `ValidateAsync` | `P/CassandraConnection.cs` | `CassandraConnectionTests.A_keyspace_that_does_not_exist_keeps_the_one_in_use`, `CassandraConnectionTests.The_keyspace_outlives_the_connection` (both call them) | Done |
| 5.2-9 `AddParameter` keeps the text; the command converts to the marker's type | `P/CassandraCommand.cs` | `CassandraConnectionTests.Named_values_are_converted_to_their_markers_types`, `CassandraConnectionTests.Positional_values_need_one_for_each_marker`; real servers: `CassandraIntegrationTests.Values_for_bind_markers_get_the_type_the_server_names` | Done |
| 5.2-10 Server warnings reach the user, the one about `USE` with prepared statements never | `P/CassandraCommand.cs` | `CassandraConnectionTests.A_servers_warning_is_told_once_and_the_one_about_preparing_use_never` | Done |
| 5.2-11 The constants: `CloseAbortsCommand`, `StopOnBatchError`, `LifetimeFor`, `DatabaseScopedConnections`, `GetSpidAsync`, `LinkedServers`, `RenameScripts`, `ResultOrigins`, and the traits `DefaultDatabase`, `DefaultSchema`, `ReadsRemainingRows` | `P/CassandraProvider.cs`: all as the plan says | `CassandraRefusalTests` asserts each value | Done |
| 5.2-12 `OutcomeUnknown` and `OutcomeKnown` | `P/CassandraErrors.cs` | `CassandraFailureTests.A_servers_error_is_shown_and_the_statement_is_not_sent_again` (both values for every error code), `CassandraRunTests.Only_Cassandras_answer_settles_a_statement` | Done |
| 5.2-13 `ListDatabasesAsync` with the system keyspaces marked | `P/CassandraMetadata.cs` | `CassandraMetadataTests.Keyspaces_come_by_name_with_the_servers_own_marked` | Done |

## §5.3 Running a statement

`CassandraFailureTests.The_texts_are_the_plans` holds the sentences of this section as literals.

| Requirement | Code | Test | Status |
|---|---|---|---|
| 5.3-1 One statement for each request, a newline at the end, never a text without a token | `P/CassandraCommand.cs`, `I/CqlScript.cs` | `CassandraConnectionTests.Every_text_ends_its_line_carries_the_consistency_and_no_time_of_its_own`, `CommentsOnlyRunTests` | Done |
| 5.3-2 Page size 10, times 10 up to 5,000, about 4 MiB; follow only the "more pages" flag | `P/CassandraCommand.cs`, `P/CassandraDataReader.cs` | `CassandraConnectionTests.Pages_start_at_ten_rows_and_grow_by_ten_up_to_five_thousand`, `CassandraConnectionTests.Pages_of_wide_rows_stay_near_four_mebibytes`, `CassandraConnectionTests.An_empty_page_is_not_the_end` | Done |
| 5.3-3 The row limit costs at most one more row | `P/CassandraCommand.cs` | `CassandraConnectionTests.The_row_limit_is_asked_for_and_not_more`, `CassandraRunTests.The_row_limit_reaches_the_pages` | Done |
| 5.3-4 An aggregate's page follows the server's estimate (§10.3) | `P/CassandraCommand.cs` | `CassandraConnectionTests.An_aggregates_page_comes_from_the_size_of_the_tables_partitions`; real servers: `CassandraIntegrationTests.An_aggregates_page_follows_the_servers_estimate` | Done |
| 5.3-5 Affected rows are -1, and the UI says "The statement returned no result set." | `P/CassandraDataReader.cs`, `W/results/ResultsPanel.tsx` (the same words) | `ResultsPanel.test.tsx` (the whole sentence) | Done |
| 5.3-6 Cancel between pages stops asking and keeps the connection | `P/CassandraDataReader.cs` | `CassandraFailureTests.A_cancel_between_pages_ends_the_read_and_keeps_the_connection` | Done |
| 5.3-7 Cancel inside a page closes the socket and says what the server may still do | `P/CassandraCommand.cs`, `P/CassandraErrors.cs` | `CassandraFailureTests.A_cancel_in_the_middle_of_a_statement_closes_the_socket_and_says_what_may_follow`, `CassandraRunTests.A_cancel_says_once_what_the_statement_may_still_do`; real servers: `CassandraClientTests.A_cancel_ends_a_long_read_and_the_next_connection_works` | Done |
| 5.3-8 Cancel after a lightweight transaction was answered tells the answer | `P/CassandraErrors.cs` | `CassandraFailureTests.A_cancel_after_a_conditional_write_was_answered_still_tells_the_answer`, `CassandraRunTests.A_cancel_after_the_answer_tells_the_answer_and_nothing_else` | Done |
| 5.3-9 The command timeout ends as Cancel does | `P/CassandraCommand.cs` | `CassandraFailureTests.The_command_timeout_ends_a_statement_the_same_way`, `CassandraRunTests.The_query_timeout_ends_the_same_way_with_Cores_error` | Done |
| 5.3-10 After DDL: up to 10 s for the nodes to agree, else a warning | `P/CassandraCommand.cs` | `CassandraConnectionTests.A_schema_change_waits_until_the_nodes_agree`, `CassandraFailureTests.Nodes_that_do_not_agree_after_a_schema_change_are_told_of`; three nodes: `CassandraClusterTests.A_schema_change_a_silent_node_has_not_seen_is_done_with_a_warning` | Done |
| 5.3-11 `[applied]` false: "Not applied: the condition was not met." and, with more columns, "The result shows the current values." | `P/CassandraDataReader.cs` | `CassandraConnectionTests.A_condition_that_was_not_met_is_said`, `CassandraConnectionTests.A_conditional_batch_that_was_not_applied_shows_every_row_of_its_answer` (literals) | Done |

## §5.4 Types to Arrow

| Requirement | Code | Test | Status |
|---|---|---|---|
| 5.4-1 The table of types | `P/CassandraDataReader.cs`, `P/CassandraValues.cs` | `CassandraConnectionTests.Cells_come_back_as_their_own_types_and_null_is_not_empty`; real servers: `CassandraIntegrationTests.A_tab_uses_a_keyspace_reads_every_type_is_cancelled_and_runs_again` | Done |
| 5.4-2 decimal and varint exact, a huge scale never expanded | `P/CassandraValues.cs` | `CassandraValueTests.Every_recorded_value_reads_shows_and_writes_as_measured`, `CassandraSecurityTests.Numbers_and_nested_texts_have_a_length` | Done |
| 5.4-3 An unknown custom type is hex with its type name | `P/CassandraTypes.cs` | `CassandraValueTests.A_class_name_that_does_not_parse_stays_an_unknown_type_shown_as_hex` | Done |
| 5.4-4 A date or timestamp outside years 1–9999 ends the result, names the column and says how to select it | `P/CassandraDataReader.cs` | `CassandraConnectionTests.A_cell_its_column_cannot_show_ends_the_result_and_keeps_the_connection` | Done |
| 5.4-5 Null and empty stay apart; an empty value has the literal `blobAsInt(0x)` | `P/CassandraValues.cs` | `CassandraConnectionTests.Cells_come_back_as_their_own_types_and_null_is_not_empty`; real servers: `CassandraIntegrationTests.The_literals_of_Copy_as_IN_are_the_servers` | Done |

## §5.5 Metadata

| Requirement | Code | Test | Status |
|---|---|---|---|
| 5.5-1 From `system_schema` and `system_virtual_schema`; a hash of the rows is the change stamp | `P/CassandraCatalog.cs`, `P/CassandraMetadata.cs` | `CassandraMetadataTests.A_marker_moves_with_every_change_of_its_own_table`, `CassandraMetadataTests.A_marker_moves_with_its_own_object_whatever_its_kind`; real servers: `CassandraMetadataIntegrationTests.A_refresh_sees_a_new_index_a_comment_and_a_type_s_new_field` | Done |
| 5.5-2 Kinds and notes, no new `ObjectKind` | `P/CassandraCatalog.cs` | `CassandraMetadataTests.Every_kind_of_object_is_listed_with_what_belongs_to_it`, `CassandraMetadataTests.A_virtual_table_says_that_it_is_this_nodes_own`; real servers: `CassandraMetadataIntegrationTests.The_explorer_lists_every_kind_with_its_key_its_indexes_and_its_note` | Done |
| 5.5-3 The primary key is a unique key; secondary and SAI indexes are `NotAKey` | `P/CassandraCatalog.cs` | `CassandraMetadataTests.Tables_come_with_their_columns_in_the_order_of_a_star_and_their_key`, `CassandraMetadataTests.Every_kind_of_object_is_listed_with_what_belongs_to_it` | Done |
| 5.5-4 Key role, position and direction on `SnapColumn`, with a migration of the store | `sidecar/Querithm.Contract/Metadata.cs`, `sidecar/Querithm.Core/Store/LocalStore.cs` | `CassandraMetadataTests.Each_column_says_what_it_is_in_the_key`, `StoreMigrationTests.A_v19_file_gains_the_key_role_and_only_its_Cassandra_objects_are_read_again` | Done |
| 5.5-5 No `COUNT(*)`; row counts stay empty | `P/CassandraMetadata.cs` | `CassandraMetadataTests.Tables_come_with_their_columns_in_the_order_of_a_star_and_their_key` (the row counts are empty) | Done |
| 5.5-6 Script as CREATE is the server's `DESCRIBE`, with the table's indexes, by type and name | `P/CassandraScripter.cs` | `CassandraMetadataTests.The_definition_is_the_servers_text_of_the_table_and_its_indexes`; real servers: `CassandraMetadataIntegrationTests.The_servers_text_makes_every_object_again` | Done |
| 5.5-7 A role without grants sees the catalog; `system_views` is refused by the server | `P/CassandraCatalog.cs` | `CassandraMetadataIntegrationTests.A_read_only_role_sees_the_same_objects_and_their_scripts`, `CassandraIntegrationTests.A_role_without_a_permission_gets_the_servers_refusal` | Done |

## §5.6 Changes in shared code

| Requirement | Code | Test | Status |
|---|---|---|---|
| 5.6-1 Pool and session manager (P) | `sidecar/Querithm.Core/Sessions/` | `PooledDatabaseTests` | Done |
| 5.6-2 A typed write with an unknown outcome says so (P) | `sidecar/Querithm.Core/Execution/ExecutionService.cs` | `OutcomeUnknownTests` (Cassandra is in its table) | Done |
| 5.6-3 `Engine.Cassandra`, `Dialect.Cql`, contract regenerated (S4) | `sidecar/Querithm.Contract/Core.cs`, `W/ipc/contract.ts` | `CockroachDbTests` | Done |
| 5.6-4 `EngineName` and the option `cassandraConsistency` with a fixed list (S4) | `sidecar/Querithm.Core/Sessions/ProfileRules.cs` | `CassandraRefusalTests.The_consistency_levels_a_profile_may_hold_are_the_clients`, `RunOptionRulesTests.The_levels_of_a_run_are_the_clients` | Done |
| 5.6-5 One certificate check for ClickHouse and Cassandra (S3) | `sidecar/Querithm.Contract/Providers/ServerCertificate.cs` | `CassandraSecurityTests.The_certificate_is_checked_by_the_profiles_rule_before_anything_is_sent` | Done |
| 5.6-6 Key role and its migration (S5) | As 5.5-4 | `StoreMigrationTests.Only_the_Cassandra_provider_sets_a_key_role` | Done |
| 5.6-7 A default method hands a command its `ExecuteOptions` (S4) | `sidecar/Querithm.Contract/Providers/IDbProvider.cs` | `CassandraRunTests.Only_Cassandra_prepares_a_command_from_the_runs_options` | Done |
| 5.6-8 `ExecuteOptions.Consistency`, `SerialConsistency`, `Tracing` (S7), refused on other engines | `sidecar/Querithm.Contract/Queries.cs`, `sidecar/Querithm.Core/Execution/RunOptionRules.cs` | `RunOptionRulesTests.Only_Cassandra_takes_a_level_or_a_trace`, `CassandraTraceTests.Every_level_a_run_may_ask_for_is_the_one_that_is_sent` | Done |
| 5.6-9 Host: registered, behind the flag, self-test, warm-up, trim roots (S4) | `sidecar/Querithm.Host/EngineSetup.cs`, `Program.cs`, `LanguageWarmup.cs`, `Querithm.Host.csproj` | `EngineRegistryTests.The_shipped_build_exposes_every_engine_and_the_flag_still_hides_one_named_behind_it`, `MemoryAuditLanguageTests.The_warmup_text_of_CQL_is_CQL` | Done |

## §6 CQL language

| Requirement | Code | Test | Status |
|---|---|---|---|
| 6-1 Own tokenizer: comments not nested, strings, `$$`, names, constants | `I/CqlTokenizer.cs` | `CqlTokenizerTests.What_the_server_reads_has_no_lexical_error`, `CqlTokenizerTests.No_probe_hides_a_statement_beside_it`; real servers: `CqlProbesIntegrationTests.The_tokenizer_reads_every_probe_as_the_server_does` | Done |
| 6-2 Bind markers `?` and `:name`, the `:` of a map | `I/CqlMarkers.cs`, `W/editor/completion/cqlParams.ts` | `CqlTokenizerTests.Markers_are_the_servers`, `CqlClassifierTests.Bind_markers_are_found_where_they_stand`, `cqlParams.test.ts` "in a map the first ':' after a key is the separator" | Done |
| 6-3 The project and its parts; the join-and-scope model is not used | `I/`: all files named in the plan | The `Cql*Tests` suites | Done |
| 6-4 Splitting on `;`, a batch stays whole, an unclosed batch is refused with the exact text | `I/CqlScript.cs`, `W/editor/completion/cqlStatements.ts` | `CqlClassifierTests.A_script_is_cut_into_its_requests`, `cqlStatements.test.ts` "a cursor anywhere in a batch sends the whole batch, never one of its writes", `CqlClassifierTests.What_is_not_cql_is_refused_with_its_own_words` | Done |
| 6-5 Guard: `DROP`, `TRUNCATE`, `ALTER`, `CREATE OR REPLACE` are destructive | `I/CqlClassifier.cs` | `CqlClassifierTests.What_a_statement_removes_is_a_finding`, `CassandraLanguageSecurityTests.Nothing_hides_a_destructive_statement` | Done |
| 6-6 Guard: rule `deleteRange`; each statement of a batch is classified | `I/CqlClassifier.cs` | `CqlClassifierTests.What_a_statement_removes_is_a_finding` | Done |
| 6-7 Guard: writes ask on Production only; an unknown first word asks there too | `I/CqlClassifier.cs` | `CqlClassifierTests.An_unknown_first_word_was_not_checked`, `CassandraLanguageSecurityTests.What_was_not_read_is_asked_about`, `CassandraLanguageSecurityTests.No_flag_lifts_a_refusal` | Done |
| 6-8 `ReadEffect`: Write, None, Possible; Cassandra is in the table of `OutcomeUnknownTests` | `I/CqlClassifier.cs`, `I/CqlRequest.cs` | `CqlClassifierTests.What_a_request_without_an_answer_may_have_done`, `CqlRequestTests.It_is_the_guards_own_reading` | Done |
| 6-9 cqlsh commands refused with the texts of the table; `DESCRIBE` is sent | `I/CqlRefusals.cs` | `CqlClassifierTests.What_is_not_cql_is_refused_with_its_own_words`, `CqlClassifierTests.Cql_is_not_refused`, `CassandraRefusalTests.What_is_no_CQL_is_refused_before_it_is_sent` | Done |
| 6-10 Trait `singleTableQueries`: no aliases, joins, subqueries, `UNION`, `HAVING`, `WITH` | `W/engines.ts`, `W/editor/completion/singleTable.ts` | `singleTable.test.ts`, `engines.test.ts`, `CqlCompletionTests.No_joins_aliases_or_subqueries` | Done |
| 6-11 Key columns first in `WHERE`, only clustering columns in `ORDER BY`, no key column in `SET` | `I/CqlCompletion.cs`, `W/editor/completion/singleTable.ts` | `CqlCompletionTests.The_key_decides_which_columns_come_and_in_what_order`, `singleTable.test.ts` (shared list `cql-places.json`) | Done |
| 6-12 `USING TTL`, `USING TIMESTAMP`, `IF [NOT] EXISTS`, `PER PARTITION LIMIT` where they belong; `ALLOW FILTERING` last | `I/CqlCompletion.cs` | `CqlCompletionTests.The_words_that_can_follow_in_the_order_of_the_grammar`, `CqlCompletionTests.Allow_filtering_is_last` | Done |
| 6-13 Live checks of the plan, silent when unsure and on virtual keyspaces | `I/CqlChecks.cs`, `I/CqlTables.cs` | `CqlCheckTests.What_the_server_would_refuse`, `CqlCheckTests.Nothing_that_is_not_certain`; real servers: `CassandraEditorIntegrationTests.What_the_live_checks_mark_is_what_the_server_refuses` | Done |
| 6-14 Built-in functions with a first version, checked on the servers | `I/CqlBuiltins.cs`, `sidecar/Querithm.Intelligence.Catalog/Data/cassandra.json` | `CassandraEditorIntegrationTests.The_bundled_functions_are_the_servers`, `CqlCompletionTests.Functions_are_the_servers_versions` | Done |
| 6-15 `USE ks;` not yet run gives completion; the banner compares names as CQL does | `W/editor/providers.ts`, `W/app/QueryTab.tsx` | `providers.test.ts` describe "Cassandra", `QueryTab.test.tsx` (rows for Cassandra) | Done |
| 6-16 Formatter: tokens compared before and after, else the text unchanged | `W/editor/cqlFormat.ts` | `cqlFormat.test.ts` "nothing but the layout changes" | Done |
| 6-17 `BEGIN TRANSACTION` refused, exact text | `I/CqlRefusals.cs` | `CqlClassifierTests.What_is_not_cql_is_refused_with_its_own_words` | Done |

## §7 UI

| Requirement | Code | Test | Status |
|---|---|---|---|
| 7-1 The two tables of traits | `W/engines.ts` | `engines.test.ts` "Cassandra (Phase D8, hidden engine)" (the whole row is compared) | Done |
| 7-2 New traits `databaseNoun`, `consistency`, `queryTracing` for every engine | `W/engines.ts` | `engines.test.ts` | Done |
| 7-3 One address: "Querithm connects to one node. Enter one address." and the hint on this node | `W/connections/ProfileEditor.tsx` | `ProfileEditor.cassandra.test.tsx` "takes one address: a list is refused before it is sent, and the hint says only this node is used" (literals) | Done |
| 7-4 "Database" is "Keyspace" and optional; no datacenter field | `W/connections/ProfileEditor.tsx` | `ProfileEditor.cassandra.test.tsx`, `profileEditor.database-list.test.tsx` "Keyspace list on Cassandra" | Done |
| 7-5 Explorer: `uuid · partition key 1`, `timestamp · clustering ↓`, `text · static` | `W/explorer/` | `cassandraTree.test.ts` "a key column says its part in the key in words, and no NOT NULL" | Done |
| 7-6 Select top writes `SELECT * FROM ks.t LIMIT 100;` | `P/CassandraScripter.cs` | `CassandraMetadataTests.The_definition_is_the_servers_text_of_the_table_and_its_indexes` (literal, on three lines) | Done |
| 7-7 "Count rows" refused, exact text | `W/explorer/menus.ts` | `menus.test.ts` "object menus (Cassandra)" | Done |
| 7-8 INSERT template says that INSERT replaces a row; counter tables get only UPDATE | `W/explorer/` | `Explorer.test.tsx` "Cassandra (Phase D8 S5)", `menus.test.ts` "object menus (Cassandra)"; real servers: `CassandraMetadataIntegrationTests.The_templates_say_what_the_server_does` | Done |
| 7-9 Plan wording for an engine without any plan | `W/app/runRefusal.ts` | `actions.test.ts` "plan: the reason is said without a hint to Explain, and nothing is sent" | Done |
| 7-10 Tx and Plan greyed with the sidecar's reason | `W/app/TopBar.tsx` | `Bars.test.tsx` "ClickHouse and Cassandra are the engines whose Tx is greyed", "Cassandra is the engine without any plan" | Done |
| 7-11 Consistency chip beside the row limit | `W/app/ConsistencyChip.tsx` | `Bars.test.tsx` "a Cassandra tab has the consistency level right after the row limit", `ConsistencyChip.test.tsx` "shows on a Cassandra tab only" | Done |
| 7-12 Tracing switch in Messages, off by default, says that it costs work | `W/results/MessagesPanel.tsx` | `MessagesPanel.test.tsx` "MessagesPanel: Cassandra" | Done |
| 7-13 Collections, UDTs and vectors open as CQL literals | `W/results/viewers/detect.ts`, `CellViewerPanel.tsx` | `detect.test.ts`, `CellViewerPanel.test.tsx` | Done |
| 7-14 "Fetch all rows": "Runs the query again and reads every page." | `W/app/engineNotes.ts` | `ResultsPanel.test.tsx` (literal) | Done |
| 7-15 "Copy as IN": uuid, duration and blob bare, collections refused | `W/results/cqlIn.ts` | `cqlIn.test.ts`; real servers: `CassandraIntegrationTests.The_literals_of_Copy_as_IN_are_the_servers` | Done |
| 7-16 ER diagram: "Cassandra has no foreign keys, so no links are drawn." | `W/engines.ts` | `ErdTab.test.tsx`, `engines.test.ts` (literals) | Done |
| 7-17 Production dialog for TRUNCATE, exact text, no promise of a snapshot | `I/CqlClassifier.cs` | `CqlClassifierTests.Truncate_says_what_goes_and_that_it_does_not_come_back` | Done |
| 7-18 Write confirmations add "Each write takes effect at once and cannot be rolled back." | `W/app/engineNotes.ts` | `actions.test.ts`, `Dialogs.test.tsx` | Done |
| 7-19 Own mark, a ring of nodes in `#4d8b31` | `W/connections/EngineLogo.tsx` | `engineMarkColors.test.ts` (loops over every engine) | Done |
| 7-20 Not in the picker until S11 | `W/engines.ts` (`hidden`) | `engines.test.ts`, `ProfileEditor.cassandra.test.tsx` "is offered only when the sidecar exposes it" | Done |
| 7-21 The shared SQL snippets are hidden for CQL (§12 S4) | `W/engines.ts` (`sharedSnippets`) | `snippets.test.tsx` "CQL leaves out the built-in snippets for every dialect", `engines.test.ts` | Done |
| 7-22 `Partial<Record<…>>` tables and `dialect ===` chains checked by hand | CQL or Cassandra has its own row in `menus.ts` (`ALTER_REFUSAL`), `follow.ts` (`IS_REST`), `typeFamily.ts`, `detect.ts`, `engineNotes.ts`, `runRefusal.ts`, `keywords.ts`. None in `UNNAMED_CATALOG`, `COLUMN_RENAME_REFUSAL`, `BUILTIN_ROW_SOURCES`, `PRIVILEGES`, `CLAUSE_BEFORE`, `AS_OF`, `SEPARATOR`. The first two are not needed (a keyspace has a name of its own; rename is refused as a whole). The scanner's tables are not reached, because CQL goes to `singleTable.ts`. The words of `GRANT` come from `I/CqlCompletion.cs` | – (checked by hand on 2026-12-24, table by table, as this row lists) | Done |

## §8 Security

| Requirement | Code | Test | Status |
|---|---|---|---|
| 8-1 Verify full by default; Verify CA, Require, Disable | `P/CassandraTls.cs` | `CassandraSecurityTests.Tls_is_on_and_checked_unless_the_profile_says_otherwise`; real servers: `CassandraIntegrationTests.TLS_is_checked_unless_the_profile_says_otherwise` | Done |
| 8-2 Require warns under Encryption and beside both offers | `W/app/engineNotes.ts`, `W/connections/ProfileEditor.tsx`, `W/app/Dialogs.tsx` | `profileEditor.tls-matrix.test.tsx`, `profileEditor.tls-recovery.test.tsx`, `tlsCert.test.tsx` (literal) | Done |
| 8-3 Never plain text after TLS failed; nothing fetched from an address in the certificate | `P/CassandraTls.cs` | `CassandraSecurityTests.A_server_without_tls_is_refused_and_never_spoken_to_in_plain_text`, `CassandraSecurityTests.An_address_inside_the_certificate_is_never_dialled` | Done |
| 8-4 "This server did not answer with TLS. …", exact text | `P/CassandraErrors.cs` | `CassandraSecurityTests.A_server_without_tls_is_refused_and_never_spoken_to_in_plain_text`, `CassandraSecurityTests.A_protocol_error_in_answer_to_the_handshake_reads_as_no_tls` | Done |
| 8-5 "Prefer" refused | `P/CassandraConnections.cs` | `CassandraRefusalTests.A_profile_is_refused_with_what_to_choose_instead` | Done (quote marks differ) |
| 8-6 Disable against a TLS-only server, exact text | `P/CassandraErrors.cs` | `CassandraSecurityTests.A_server_that_accepts_only_tls_says_so_to_a_plain_connection` | Done |
| 8-7 Password only after TLS, only to this endpoint, only for a known sign-in; else the exact text | `P/CassandraConnection.cs` | `CassandraSecurityTests.The_password_is_sent_once_and_only_when_it_is_asked_for`, `CassandraSecurityTests.Only_a_known_password_sign_in_gets_the_password` | Done |
| 8-8 Limits on frame, columns, type depth and cell, each with a test | `P/CassandraFrames.cs` (`CassandraLimits`) | `CassandraFrameTests.A_frame_length_out_of_range_is_refused`, `CassandraSecurityTests.Column_descriptions_have_a_size`, `CassandraSecurityTests.Types_have_a_depth_and_a_number`, `CassandraSecurityTests.A_cell_has_a_size` | Done |
| 8-9 A length from the server sizes no buffer; the buffer grows with the bytes | `P/CassandraFrames.cs` | `CassandraSecurityTests.A_length_from_the_server_takes_no_memory`, `CassandraFrameTests.A_large_frame_grows_its_buffer_with_the_bytes_that_arrive` | Done |
| 8-10 Paging state never stored or logged | `P/CassandraDataReader.cs` | `CassandraSecurityTests.A_paging_state_is_sent_back_as_it_came_and_shown_nowhere` | Done |
| 8-11 Redaction: `PASSWORD`, `HASHED PASSWORD`, `OPTIONS` map, `LOGIN`, `$$…$$`, `//` comments | `I/CqlRedaction.cs`, `sidecar/Querithm.Core/Logging/LogScrubber.cs` | `SecretRedactionTests.Cassandra_secrets_are_masked_on_its_tokens` (a case for each), `SecretRedactionTests.An_error_that_quotes_a_secret_is_masked_too`, `CassandraLanguageSecurityTests.A_cql_maps_secret_never_reaches_a_log` | Done |
| 8-12 No query text and no row value in logs or errors | `P/CassandraErrors.cs` | `CassandraSecurityTests.No_error_or_text_of_the_client_repeats_a_secret_a_value_or_a_statement` | Done |
| 8-13 SSH: one socket for each open, none for Cancel; allowed on macOS; Verify full checks the real name | `P/CassandraConnections.cs` | `CassandraSshTests.Every_socket_comes_in_its_own_connect_window_and_a_cancel_needs_none`, `EngineRegistryTests.SSH_is_allowed_on_every_system_for_Cassandra_which_opens_one_socket_for_a_connection`, `CassandraSecurityTests.Through_a_tunnel_the_certificate_is_checked_against_the_real_name` | Done |
| 8-14 Client certificates and Astra bundles: said in the dialog; a server that wants a certificate is refused with the reason | `W/connections/ProfileEditor.tsx`, `P/CassandraTls.cs` | `ProfileEditor.cassandra.test.tsx` "shows the client certificate and the Astra bundle as unavailable, with the reason", `CassandraSecurityTests.A_server_that_wants_a_client_certificate_is_refused_with_the_reason` | Done (the first text has a label before it) |

## §9 When things fail

| Requirement | Code | Test | Status |
|---|---|---|---|
| 9-1 Node down at open | `P/CassandraErrors.cs` | `CassandraFailureTests.A_node_that_is_down_is_named` | Done |
| 9-2 Node lost mid-page: the rows so far, the rest not read, the two sentences on this node | `P/CassandraErrors.cs`, `P/CassandraDataReader.cs` | `CassandraFailureTests.A_node_lost_between_pages_keeps_the_rows_that_came`, `CassandraFailureTests.Only_a_lost_connection_is_told_that_no_other_node_is_tried`, `CassandraRunTests.A_result_that_fails_between_pages_shows_the_rows_that_came` | Done |
| 9-3 Write timeout, write failure or lost connection: "The write may or may not have been applied. …"; a batch may be half done | `P/CassandraErrors.cs`, `ExecutionService.cs` | `CassandraRunTests.An_error_that_leaves_the_write_in_doubt_is_still_told`, `CassandraFailureTests.A_batch_that_timed_out_may_be_half_done`, `CassandraFailureTests.A_batch_cut_by_a_lost_connection_may_be_half_done`; three nodes: `CassandraClusterTests.A_node_that_dies_during_a_write_leaves_it_open_and_it_is_never_sent_again` | Done |
| 9-4 Not enough replicas: needed and alive, not retried, "may be partly written" | `P/CassandraErrors.cs` | `CassandraFailureTests.A_servers_error_is_shown_and_the_statement_is_not_sent_again`; real servers: `CassandraIntegrationTests.A_level_the_nodes_cannot_meet_names_what_it_needs`; three nodes: `CassandraClusterTests.A_refused_batch_over_several_partitions_can_be_partly_written` | Done |
| 9-5 Read timeout: "No data was changed." | `P/CassandraErrors.cs` | `CassandraFailureTests.A_servers_error_is_shown_and_the_statement_is_not_sent_again` (literal, and the connection stays usable) | Done |
| 9-6 Cancel or command timeout | §5.3 | Rows 5.3-6 to 5.3-9; `CancelRecoveryTests.A_cassandra_read_that_stops_between_its_pages_ends_on_cancel_and_the_tab_runs_on` | Done |
| 9-7 Nodes disagree after DDL: done, with a warning | `P/CassandraCommand.cs` | `CassandraFailureTests.Nodes_that_do_not_agree_after_a_schema_change_are_told_of`, `CassandraFailureTests.A_check_that_fails_does_not_fail_the_schema_change` | Done |
| 9-8 No clear answer to `USE`, or another keyspace in it: dropped | `P/CassandraConnection.cs` | `CassandraFailureTests.An_answer_to_USE_that_is_none_drops_the_connection`, `CassandraFailureTests.An_answer_to_USE_that_names_another_keyspace_drops_the_connection` | Done |
| 9-9 Password changed or expired: sign-in failed | `P/CassandraErrors.cs` | `CassandraFailureTests.A_refused_sign_in_ends_the_open` | Done |
| 9-10 SSH tunnel lost: named, the next run opens it again | `P/CassandraErrors.cs`, `ExecutionService.cs` | `CassandraSshTests.A_lost_tunnel_is_named_and_the_next_run_opens_another`, `CassandraSshTests.A_tunnel_lost_between_two_pages_keeps_the_rows_and_says_the_rest_was_not_read`; real bastion: `CassandraTunnelTests.A_tab_runs_is_cancelled_and_survives_a_lost_tunnel` | Done |
| 9-11 Node not reachable from the SSH server, no advice on encryption | `P/CassandraTls.cs` | `CassandraSshTests.An_address_the_SSH_server_cannot_reach_is_named_and_no_encryption_mode_is_advised` (literal) | Done |
| 9-12 Malformed or oversized reply: dropped | `P/CassandraFrames.cs` | `CassandraFailureTests.A_reply_that_cannot_be_read_drops_the_connection`, `CassandraFailureTests.A_page_whose_cells_lie_drops_the_connection`, `CassandraFuzzTests` | Done |
| 9-13 Sidecar stops or restarts: as for every engine | ARCH §4; nothing of Cassandra's own | The suites of all engines | Done |
| 9-14 Each write is seen exactly once by the fake server | `T/Fakes/FakeCassandraServer.cs` (keeps every statement it got) | `CassandraFailureTests.A_servers_error_is_shown_and_the_statement_is_not_sent_again`, `CassandraFailureTests.A_connection_lost_after_a_write_was_sent_leaves_its_outcome_open`, `CassandraSshTests.A_lost_tunnel_is_named_and_the_next_run_opens_another` (each compares the list of statements) | Done |
| 9-15 Every wait has a token or a limit; no new `CancellationToken.None` | None in `P/` and `I/` | `ArchitectureRulesTests` | Done |

## §10 Spike S0

| Requirement | Code | Test | Status |
|---|---|---|---|
| 10-1 The twelve questions are answered in the plan | Plan §10.1 to §10.7 | `CassandraValueTests` and `CqlTokenizerTests` run on the recorded answers | Done |
| 10-2 What is not answered is named | Plan §10.8: Cassandra 4.0 was not started; `LOCAL_QUORUM` over two datacenters was not tried | – | Done |

## §11 Tests

| Requirement | Code | Test | Status |
|---|---|---|---|
| 11-1 A fake v4 server that stalls, drops, lies and keeps the writes | `T/Fakes/FakeCassandraServer.cs` | Used by the suites below | Done |
| 11-2 `CassandraFrameTests` and random bytes | – | `CassandraFrameTests`, `CassandraFuzzTests.Broken_replies_end_in_the_clients_own_errors` | Done |
| 11-3 `CassandraValueTests`: the type sheet | `T/Cassandra/` (recorded values) | `CassandraValueTests.Every_recorded_value_reads_shows_and_writes_as_measured` | Done |
| 11-4 `CassandraFailureTests`: a case for each row of §9 | – | Rows 9-1 to 9-9 and 9-12 there or in `CassandraRunTests`; 9-10 and 9-11 in `CassandraSshTests` | Done |
| 11-5 `CassandraKeyspaceTests` | – | Rows 4-4 and 4-5 | Done |
| 11-6 `CassandraRefusalTests`: every refusal and its text | – | Rows 2-7 to 2-14 | Done |
| 11-7 `CqlTokenizerTests`, `CqlClassifierTests`, `CqlCompletionTests`, `CqlCheckTests` | – | Rows of §6 | Done |
| 11-8 `CassandraSecurityTests`: no peer dialled, TLS, hostile sizes and depth | – | Rows of §8 | Done |
| 11-9 Bypasses by comment, `$$` and batch | – | `CassandraLanguageSecurityTests.Nothing_hides_a_destructive_statement` | Done |
| 11-10 Integration: runs and metadata on 5.0 and 4.1 | – | `CassandraClientTests`, `CassandraIntegrationTests`, `CassandraMetadataIntegrationTests` | Done |
| 11-11 Integration: built-ins | – | `CassandraEditorIntegrationTests.The_bundled_functions_are_the_servers` | Done |
| 11-12 Integration: tokenizer parity | – | `CqlProbesIntegrationTests.The_tokenizer_reads_every_probe_as_the_server_does` | Done |
| 11-13 Integration: tunnel | – | `CassandraTunnelTests` | Done |
| 11-14 Integration: timings | `TI/Cassandra*Tests`; `scripts/bench/run.mjs --cassandra` | Rows 13-1 to 13-6, on the 4.1 and 5.0 nodes | Done |
| 11-15 Vitest: `cqlStatements`, `cqlParams`, `cqlFormat`, `cassandraTree`, `ConsistencyChip`, and the profile's suite | `W/` | All six exist; the last is `ProfileEditor.cassandra.test.tsx` | Done |
| 11-16 A Cassandra case in the named existing suites | – | `CancelRecoveryTests`, `EngineRegistryTests`, `ConnectionStringPasteMatrixTests`, `SecretRedactionTests`, `SecretAtRestMatrixTests`, `ProviderTlsHardeningTests`, `LexicalParityTests`, `IdentifierIdentityTests`, `LiveCheckTests`, `ObjectIdSafetyTests`, `Tier2ColumnTests`, `Tier2NameMatchTests`: each has one | Done |
| 11-17 Suites that loop over every engine | – | Also `LargeSchemaTests`, `CompletionPkFlagTests`, `LargeSchemaModeTests`, `OutcomeUnknownTests`, `CommentsOnlyRunTests`, `SystemCatalogTests` have a case | Done |
| 11-18 `Tier2ColumnRowTests` and `Tier2ScopeTests` leave CQL out by name, with the reason | – | Read in both | Done |
| 11-19 The assertions that had to change in S4 | – | `EngineRegistryTests` (`BehindFlag` is Cassandra alone), `CockroachDbTests` (last members), `engines.test.ts` (`hidden`) | Done |
| 11-20 UI smoke `--cassandra` | `scripts/bench/smoke-ui.mjs --cassandra` | 0 errors on 5.0.9 (TLS) and 4.1.12 (plain), and in CI | Done |

## §12 Slices

The "Done when" column of the plan is the requirement. The numbers of the runs are in the plan's state table.

| Requirement | Code | Test | Status |
|---|---|---|---|
| 12-1 P | Merge `676c154`, follow-up `76e5577` | `PooledDatabaseTests`, `OutcomeUnknownTests`, `Bars.test.tsx` | Done |
| 12-2 S0 | Plan §10 | – | Done |
| 12-3 S1: healthy; TLS and read-only sign-in shown by `cqlsh` | `scripts/bench/docker/cassandra/` | `check.sh` in the containers (26 of 26 and 17 of 17, as reported) | Done |
| 12-4 S2: unit and bypass tests, parity list | `I/` | `Cql*Tests`, `CassandraLanguageSecurityTests`, `T/cql-probes.json` | Done |
| 12-5 S3: frame, value and failure tests, fuzz run | `P/` | Rows 11-1 to 11-4 | Done |
| 12-6 S4: full gate; `cassandra ok` on all four RIDs; not in the picker | Merge `4951146` | Gate on `dev`; `EngineRegistryTests`; the self-test on win-x64, linux-x64, osx-x64 and osx-arm64 in CI run [51628230171](https://github.com/dev-taosif-net/querithm/actions/runs/51628230171) | Done |
| 12-7 S5: metadata on 4.1 and 5.0 | Merge `f0778a8` | `CassandraMetadataTests`, `CassandraMetadataIntegrationTests` | Done |
| 12-8 S6: Vitest; metrics #4b, #5, #43, #44 | Merge `49c0644`; `bench/completion-baseline.json` has Cassandra | Rows of §6; the full gate on `dev` at 8b4f268: 13,271 sidecar tests and 12,558 Vitest tests passed. One time limit failed beside them and is since a comparison of two sizes | Done |
| 12-9 S7: UI and integration tests | Merge `cd06975` | `CassandraTraceTests`, `ConsistencyChip.test.tsx`, `CassandraIntegrationTests.A_traced_run_shows_the_servers_steps` | Done |
| 12-10 S8: tunnel tests on Windows, Linux and macOS; cluster suite | Merge `ff9863b` | `CassandraSshTests` (a stand-in for the bastion and the node) on Windows, Linux and macOS, `CassandraTunnelTests` (the real bastion and nodes) on Linux, and `CassandraClusterTests` 6 of 6 (job `cassandra-cluster`, 3 m 33 s) in CI run [51713054578](https://github.com/dev-taosif-net/querithm/actions/runs/51713054578) | Done |
| 12-11 S9: bench and smoke | Merge `8af471b`; `scripts/bench/run.mjs`, `scripts/bench/smoke-ui.mjs` | Rows 13-1 to 13-8 and 11-20 | Done |
| 12-12 S10: release gate | ARCH “Cassandra release gate” | [Security report](security-audit-2026-12-25-cassandra.md), [stress report](performance-stress-postmortem-2026-12-25-cassandra.md) | Done |
| 12-13 S11: exposure | Merge `8715625` | `EngineRegistryTests`, `engines.test.ts` | Done |

## §13 Performance targets

| Requirement | Code | Test | Status |
|---|---|---|---|
| 13-1 3.cassandra | `run.mjs` `3.cassandra` | 50 / 46 / 46 ms (target 1,000); the whole read 3.1 to 3.5 s | Done |
| 13-2 15.cassandra | `15.cassandra` | 2.0 / 1.3 / 1.3 ms (target 500) | Done |
| 13-3 9.cassandra | `9.cassandra` | 287 / 306 / 288 ms (target 3,000) | Done |
| 13-4 9b.cassandra | `9b.cassandra` | 146 / 144 / 144 ms (target 2,000) | Done |
| 13-5 11cold.cassandra | `11cold.cassandra` | 65 / 69 / 65 ms (target 300) | Done |
| 13-6 5.cassandra | `5.cassandra` | p95 15.8 / 15.7 / 15.9 ms (target 150) | Done |
| 13-7 #4b, #4f, #4h, #5h, #43, #44 with Cassandra | `perf.test.ts`, `LargeSchemaTests`, `bench/completion-baseline.json` | Measured on 2026-12-24: #4h, #5h, #44 and most of #43 pass. #4b (7.67 ms) and #4f (15.05 ms) stay over their target of 5 ms, and 43before5, 43tab, 43foreign too: all known before Cassandra | Done; the misses are in OPEN-ITEMS |
| 13-8 17 and 17.appimage | CI run [51628230171](https://github.com/dev-taosif-net/querithm/actions/runs/51628230171) | As 3-5 | Done |

## §14 Fixture, CI and packaging

| Requirement | Code | Test | Status |
|---|---|---|---|
| 14-1 Images 5.0.9 and 4.1.12, pinned by digest | `scripts/bench/docker/compose.yml` | `fixture-compose.test.ts` "runs Cassandra 5.0 and 4.1 only when asked for, pinned by digest, on their ports, with at most 2 GB each" | Done |
| 14-2 Ports 19042, 19043, 19044 to 19046 | `compose.yml` | `fixture-compose.test.ts` (both Cassandra cases) | Done |
| 14-3 Setup: password sign-in, authorizer, TLS, views and functions on, `auto_snapshot` false, two roles, no default superuser, ready marker | `scripts/bench/docker/cassandra/start.sh`, `setup.sh` | `check.sh`, which CI runs in both containers | Done |
| 14-4 Memory: 1 GB heap, 2 GB limit | `compose.yml` | `fixture-compose.test.ts` (the limit) | Done |
| 14-5 A table of 1,000,000 rows, loaded once | `scripts/bench/docker/cassandra/seed/`, `setup.sh` | `check.sh` "the 1,000,000-row table is complete" | Done |
| 14-6 `cassandra ok` in both marker loops | `ci.yml`, `release.yml` | – (read in both) | Done |
| 14-7 The profile in the integration job if both nodes fit in 4 GB and 6 more minutes | `ci.yml`: a job of its own, `integration-cassandra`, since the nodes stopped answering beside the other engines' fixtures (run 51628230171: no answer for 131 s) | CI run 51681059373: 10 minutes in all; the two nodes used 1.36 and 1.40 GiB of 2 GiB at the end | Done |
| 14-8 The cluster runs only on request | `ci.yml` job `cassandra-cluster` (input `cassandra_cluster`) | `fixture-compose.test.ts` "runs the three-node Cassandra cluster only when asked for by its own name, with small nodes and nothing kept" | Done |
| 14-9 Bench and smoke steps in CI | `ci.yml`, job `integration-cassandra`: `run.mjs --cassandra`, `smoke-ui.mjs --cassandra` | CI run 51681059373 | Done |
| 14-10 The fixture's passwords go through the fixture's secrets and `.gitleaks.toml` | `T/TestSupport.cs`, `.gitleaks.toml` | `FixtureSecretTests` (the accounts of both nodes) | Done |

"Fallback only" does not apply: there is no driver package.

## §15 Docs to change

| Requirement | Code | Test | Status |
|---|---|---|---|
| 15-1 P: ARCH §6 (pool), §7 (unknown outcome) | Both changed; they say what the code does | – | Done |
| 15-2 S4: ARCH §2, §3, §5, §6, §7, §13, §16 | All changed. §13 rule 4 has D2. §16 has the own client, the refusals and Cancel | – | Done. The sentence of §5 now names varint, decimal and inet |
| 15-3 S5–S8: ARCH §8, §9, §10, §12, §13.4 | All changed; read against the code, no difference found | – | Done |
| 15-4 S9: ARCH §14 rows | ARCH §14: rows for each id of §13, and `3tls`, `11lat`, `9lat`, `9lat15` | – | Done |
| 15-5 S10: ARCH "Cassandra release gate" | ARCH “Cassandra release gate” | – | Done |
| 15-6 S11: the list of §15 | CLAUDE.md §2, README, `package.json`, `Cargo.toml`, `tauri.conf.json`, three skills, the issue template, `docs/release-notes/vNEXT.md`; the plan's row is gone from `docs/plans/README.md` | – | Done |

## §16 After the first version

One entry each in `docs/OPEN-ITEMS.md`, section "Apache Cassandra: refused in the first version".

| Requirement | Code | Test | Status |
|---|---|---|---|
| 16-1 Find usages | Entry read | – | Done |
| 16-2 Import | Entry read | – | Done |
| 16-3 Activity monitor | Entry read | – | Done |
| 16-4 Grid edit | Entry read | – | Done |
| 16-5 Schema compare | Entry read | – | Done |
| 16-6 Data compare | Entry read | – | Done |
| 16-7 Other products and failover | Entry read (and one more for the other kinds of sign-in) | – | Done |

## §17 Risks

| Requirement | Code | Test | Status |
|---|---|---|---|
| 17-1 A decoding bug: type sheet, fuzz test, "a value we cannot read is an error in its cell, never a guess" | `P/CassandraValues.cs`, `P/CassandraDataReader.cs` | `CassandraValueTests`, `CassandraFuzzTests`, `CassandraConnectionTests.A_cell_its_column_cannot_show_ends_the_result_and_keeps_the_connection` | Done. The plan's two sentences are corrected: such a cell ends the result with an error that names its column |
| 17-2 The client's cost: time box and gate | Plan §4 D1, §10 | – | Done |
| 17-3 Every refusal says why | `P/CassandraUnavailable.cs` | `CassandraRefusalTests` | Done |
| 17-4 Cassandra 6: `BEGIN TRANSACTION` refused; floor 4.0 | `I/CqlRefusals.cs`, `P/CassandraProduct.cs` | Rows 6-17 and 3-2. The plan's sources name 6.0 as an alpha (read 2026-12-22) | Done |
| 17-5 One node: said in the dialog and in the lost-connection error | `W/connections/ProfileEditor.tsx`, `P/CassandraErrors.cs` | Rows 7-3 and 9-2 (literals) | Done |
| 17-6 CI time and memory: measured in S0 | Plan §10.1, row 12 | – (for CI itself see 14-7) | Done |
