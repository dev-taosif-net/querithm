<!-- Draft for v0.1.11 (the latest release is v0.1.10). Rename this file to v0.1.11.md for the release. -->

Please read first

- **When a connection is lost or a run is stopped half-way, Querithm now tells you what may have happened to your data.** If a change may already be saved, the message says so and asks you to check before you run it again. "Rolled back" is said only when it is certain. Before, such a run looked as if nothing had happened.
- **A tab without a database never runs in another tab's database anymore.** Before, a tab with no database chosen could get a connection that another tab had switched to its own database.

New database: Apache Cassandra

**Apache Cassandra** (version 4.0 and later; tested with 4.1 and 5.0) is now in the New connection dialog.

- **Run CQL and read the rows page by page.** Cancel stops at the next page and keeps your connection.
- **The Object Explorer shows** keyspaces, tables with their partition and clustering columns, materialized views, indexes, types, functions, aggregates, triggers and roles, each with its CREATE script.
- **Suggestions, checks while you type and Format know CQL.** The key columns come first. Querithm marks a WHERE that leaves out part of the partition key, an ORDER BY on the wrong column and a SET of a key column.
- **Choose the consistency level for each tab**, beside the row limit. It starts at LOCAL_ONE.
- **Turn on Tracing in Messages** to see what the server did for a query.
- **TLS with full certificate checks is on by default.** You can also connect through an SSH tunnel.
- **Production:** dropping or emptying something asks first, as on every database. A DELETE asks when it can remove a range of rows (IN, <, > or token).
- **Not available for Cassandra yet, each with its reason in the app:** transactions, query plans, editing rows in the grid, import, schema and data compare, find usages and rename, and the Activity monitor.
- Querithm uses only the server you name in the connection. If that server goes down, connect to another one yourself.
- Sign-in is with a user name and password, or without sign-in. Client certificates and Kerberos are not available yet.

Running queries

- **When a query fails part-way, the grid now keeps every row that arrived before the error.** Before, the last of them (up to 9,999) could be missing.
- **When an SSH tunnel closes while a query runs, the message now says so and what to do next.** Before, it named only the lost database connection.
- **CockroachDB, MySQL, MariaDB, TiDB and Oracle: Querithm knows more statements that save your open transaction by themselves**, and says so when a run is stopped half-way.
- **Messages no longer sends you to an actual plan on SQLite, MySQL and ClickHouse**, where Querithm shows none.
- **A script with thousands of SELECTs no longer holds the window.** 10,000 of them took 142 seconds, and the window hardly answered. Now they take about 26 seconds, and you can go on working.
- **SQL Server: when the connection is cut during a run, Querithm says so at once.** If the run was changing data, it also says that you must check whether the change was saved.
- **A row with a very large amount of text or binary data (over 64 MB) is shown shortened, with a warning.** Cancel now also works in the middle of such a row.
- **Closing a tab with very large values gives their memory back.** In our test the background service went from 336 MB to 74 MB; before, it kept the 336 MB.
- **The buttons for transactions and plans are greyed, with the reason, on databases that have none.** Before, some of them sent a request that could only fail.

Editor and results

- **Format says in one sentence what it cannot read, with the line.** Before, the message could fill the screen.
- **Format Selection says why it did nothing**, and refuses a selection that starts inside a comment or a string. Before, commented-out text could become live code.
- **Format Selection keeps the line breaks and spaces around your selection.** Before, the next statement could end up on the same line.
- **DuckDB: a list, struct or map in the cell viewer is shown as DuckDB writes it.** Before, it was shown as broken JSON.
- **A result you keep on screen while you change the tab's connection still opens its cells the right way.**
- **Expand \* finds a table that has the same name as a type or a function.**

Object Explorer and status bar

- **The first entry of a table's menu now names the number of rows it really asks for**: "Select top 100" on SQLite, MySQL, TiDB, DuckDB and ClickHouse. It said 1000.
- **A new button in the status bar turns the selection bar on and off**, left of "Engine ready". It is the same setting as Settings › Editor › Show selection actions.
- **In a narrow window the connection's name stays readable longer**: the server address is shortened first.

Security

- **A password inside an error message is now hidden whole**, also when it has spaces, quotes or signs in it, or when two passwords stand side by side.
- **A password written between dollar quotes is hidden in errors and logs too.**
- **Passwords are now hidden in more places of the query history**, on every database: in an INSERT, in JSON and in a function call, for columns with names such as password, passwd or secret.
- **A server name that holds a user name and password (`user:password@server`) is refused.** Before, the password was saved with the connection as plain text. If you have such a connection, enter the name and the password in their own fields.
