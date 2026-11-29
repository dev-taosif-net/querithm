# Oracle follow-ups

## First slice. Read-only transaction state

- [ ] Start with `OracleTransactions` and the Oracle provider integration tests. Open a read-only transaction, run a typed `COMMIT`, `ROLLBACK`, and DDL in separate cases, and verify the state reported to the tab agrees with the server. Preserve the existing behavior for app-owned commit and rollback.

## Provider and UI follow-ups

- [ ] Verify the SSH tunnel peer for a listener redirect that succeeds. Cover the case in which the driver can reach the redirected target outside the expected tunnel and report a clear failure when the path cannot be kept within the tunnel.
- [ ] Fix the package scripting warning that says a package body would be lost when the user's package has no body.
- [ ] Exercise generated Execute blocks with an output parameter named `OUT` and a function output parameter named `RESULT`. `OracleScripter.ExecuteBlock` currently uses `Q$OUT` for the result cursor and `Q$RESULT` for the function result. Keep those locals distinct from parameter locals.
- [ ] Verify and clarify data compare behavior for binary sort order on non-AL32UTF8 databases and for BC `DATE` or `TIMESTAMP` keys. Test the supported ordering or the specific refusal before a sync script can be generated.
- [ ] Recheck the fresh-fixture monitor cancellation failure and the first actual plan's cursor-aging refusal. Capture the failing assertion if it recurs. Evaluate a bounded stats reread that does not rerun the user's statement.
- [ ] Verify the outstanding coverage for the pre-19c refusal, `ROWID` and `UROWID` results, the transaction-lost notice after a restart, and import cancellation recovery. Record the embedded-double-quote identifier limit in the spec if it still applies.

## Deferred authentication

- [ ] If wallet, OS, token or proxy sign-in is picked up, start with an explicit credential and file-access design. Define how existing connection-string parsing, keyring handling, and TLS verification apply. Cover the allowed credential path and the unsupported combinations before exposing a new sign-in option. [Architecture decisions](../ARCHITECTURE.md#16-deviations-from-the-original-spec)
