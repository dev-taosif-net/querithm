<!-- Draft for v0.1.11 (the latest release is v0.1.10). For the release: rename this file to v0.1.11.md and delete this line, because the update window shows it. -->

Please read first

- **When a connection is lost or a run is stopped half-way, Querithm now tells you what may have happened to your data.** If your script changes data and the change may already be saved, the message says so and asks you to check before you run it again. Before, such a run looked as if nothing had happened. A few cases are still not covered: a SELECT that calls a function which changes data, MySQL tables of the type MyISAM, a SQL Server session that an administrator ends, and a change that finishes in the moment you press Cancel. Check your data after these.
- **A tab without a database never runs in another tab's database anymore.** Before, a tab with no database chosen could get a connection that another tab had switched to its own database.
- **What you set in one tab no longer reaches another tab.** This covers a schema, a session option or a temporary table. Before, a tab could get a connection as another tab had left it, and a change could go to a table in the wrong schema. If the connection behind your tab has to be replaced, set such options again.
- **A grid edit is refused when the table was replaced after its rows were read.** The message says why. Run the query again and make the change there.
- **Querithm no longer downloads missing certificates while it connects.** On a Windows PC that has never met the root certificate of your cloud server, a connection with *Verify full* can now be refused. If that happens, choose the provider's CA file in the connection. This does not concern MySQL without a CA file, or SQL Server and Oracle without an SSH tunnel.

New database: Apache Cassandra

**Apache Cassandra** (version 4.0 and later; tested with 4.1 and 5.0) is now in the New connection dialog.

- **Run CQL and read the rows page by page.** Between two pages, Cancel stops the query and keeps your connection. While the server is still working on an answer, Cancel closes the connection, because Cassandra has no way to stop a query. The next run opens a new one, and Querithm tells you when a change may still have been made.
- **The Object Explorer shows** keyspaces, tables with their partition and clustering columns, indexes, materialized views, types, functions, aggregates and triggers. You can open the CREATE script of all of them but keyspaces; the indexes are in the script of their table.
- **Suggestions, checks while you type and Format know CQL.** The key columns come first. Querithm marks a WHERE that leaves out part of the partition key, an ORDER BY on the wrong column and a SET of a key column.
- **Choose the consistency level for each tab**, beside the row limit. It starts at LOCAL_ONE.
- **Turn on Tracing in Messages** to see what the server did for a query.
- **TLS with full certificate checks is on by default.** You can also connect through an SSH tunnel.
- **On a Production connection, Querithm asks before a dangerous statement runs,** as on every database: DROP, TRUNCATE, ALTER, and a DELETE over a range of rows (IN, <, > or token). **A DELETE with only = does not ask, even when it removes many rows.** For example, `DELETE FROM orders WHERE customer = 1` removes every order of that customer.
- **Cassandra itself has no transactions that can be rolled back and no query plans**, so Querithm offers none.
- **Not available for Cassandra yet, each with its reason in the app:** editing rows in the grid, import, schema and data compare, find usages and rename, and the Activity monitor.
- Querithm uses only the server you name in the connection. If that server goes down, connect to another one yourself.
- Sign-in is with a user name and password. If your server asks for no sign-in, choose *None* in the connection dialog, and Querithm asks for no password. Client certificates and Kerberos are not available yet.

Running queries

- **When a query fails part-way, the grid now shows the rows that arrived before the error.** Before, up to 9,999 of the last ones were missing.
- **When an SSH tunnel closes while a query runs, the message now says so and what to do next.** Before, it named only the lost database connection.
- **SQLite and DuckDB: Cancel works also when many long queries run at once.** Before, with about as many long queries as your computer has processor cores, or more, Cancel could do nothing for almost a minute on SQLite and for about 8 seconds on DuckDB, and other tabs waited too. In our test with 24 long queries on 12 cores, Cancel now took about 0.1 seconds, and never more than half a second.
- **CockroachDB, MySQL, MariaDB, TiDB and Oracle: Querithm knows more statements that save your open transaction by themselves**, and says so when a run is stopped half-way.
- **MySQL and MariaDB: actual plans.** Plan › Explain analyze runs a SELECT and shows what each step really did. Querithm asks first, takes only a SELECT (or TABLE), and undoes the run. It needs MySQL 8.0.18 or later, or any MariaDB that Querithm supports.
- **Messages no longer sends you to an actual plan on SQLite and ClickHouse**, where Querithm shows none.
- **SQL Server: after you get the right to see plans, Refresh databases turns the Plan button on.** Before, you had to connect again.
- **A notebook keeps its connection and database while its cells run.** Before, a change between two cells sent the rest of them to the other database.
- **Notebooks: Format and Comment in the toolbar now work on the cell you are in**, and you can insert a snippet there. Before, Format was off and Comment did nothing. The notebook's toolbar also has the Tracing switch for Cassandra and the DBMS_OUTPUT switch for Oracle.
- **A script with thousands of SELECTs no longer holds the window.** In our test with Cassandra, 10,000 of them took 142 seconds, and the window hardly answered. Now they take about 26 seconds, and the window keeps up. The change is the same for every database.
- **SQL Server: when the connection is cut during a run, Querithm says so at once.** If the run was changing data, it also says that the change may have been saved and that you should check.
- **A row with a very large amount of text or binary data (over 64 MB) is shown shortened, with a warning.** Cancel now also works in the middle of such a row.
- **Closing a tab with very large values gives their memory back.** In our test with Cassandra the background service went from 336 MB to 74 MB; before, it kept the 336 MB.
- **The buttons for transactions and plans are greyed, with the reason, on databases that have none.** Before, some of them sent a request that could only fail.
- **If the server ends your open transaction while Querithm reads in the background, your next query says so.** Queries that were already waiting are not run outside the transaction.
- **When a grid edit or an import loses your open transaction, Querithm now tells you.** Before, it could say "1 row written" although the connection broke right after it and the server took the change back.
- **SQL Server: you can stop a trace while your script runs.** Before, the rest of the script could end up on a connection that another tab was using.
- **SQL Server: Querithm tells you when the server skipped a COMMIT**, for example because of a setting that makes it check statements without running them. While such a setting is on, the tab shows "TX state unknown". You can still open definitions and scripts then.
- **"Fetch all rows" always runs in the database of the first run.** Before, it could run in another one after a script that switched the database itself.
- **MariaDB: each warning is shown once.** Before, some were shown twice.
- **After a network loss, Querithm checks its other connections before it uses them.**

Editor and results

- **Right-click in the results grid now opens a menu.** On a column name: copy the name, sort ascending or descending, or clear the sort. On a cell or a row number: Copy and Copy with headers. The Menu key and Shift+F10 open it too.
- **The web browser's own menu (Back, Refresh, Save as, Print) no longer opens in Querithm.** Its Refresh reloaded the whole window, and your results were gone. In text fields and on selected text you still get Cut, Copy and Paste.
- **F5 and Ctrl+R no longer reload the window while a dialog is open.**
- **Click a column in an INSERT, and only that column and its values are marked.** The same works from a value. Before, the same name elsewhere in the script was marked too, so it was hard to see which value goes where. Double-click a name to mark it everywhere in the script (not with *Reduce visual effects* on).
- **In the query editor, brackets are marked only when the cursor is beside one.** Before, the bracket in front of a column list could look selected when you clicked inside the list.
- **Suggestions no longer put a `;` at the end of a statement.** This covers SELECT, INSERT, UPDATE, DELETE, ALTER TABLE, EXEC and CALL, `orders.select` and `orders.count`, and the built-in snippets for one statement. You can go on with WHERE, JOIN or ORDER BY right away. **Type the `;` yourself where another statement follows, and after each statement inside a procedure, function or trigger.**
- **Format says in one sentence what it cannot read.** Before, the message could fill the screen.
- **Format Selection says why it did nothing**, and refuses a selection that starts inside a comment. Before, commented-out text could become live code.
- **Format no longer turns a comment into code below a line that is meant for a command-line tool**, such as `REM don't …` on Oracle, `\echo it's …` on PostgreSQL or `.print it's …` on SQLite. Before, Querithm took the apostrophe on that line for the start of a text value. Such lines now stay as you wrote them. So do rows of data in a script (below `FORMAT TSV` on ClickHouse, below `COPY … FROM STDIN` on PostgreSQL) and, on MySQL, what stands between `DELIMITER //` and `DELIMITER ;`.
- **Format names the lines when a quote looks misplaced**, and leaves the script as it is. It cannot see every such case: look at the result when a script holds lines for a tool that Querithm does not know.
- **Format Selection leaves text between dollar signs alone** (`$$a   b$$`) unless it is the body of a function or a `DO` block. Before, it could change the blanks inside a value.
- **Format Selection keeps the line breaks and spaces around your selection.** Before, the next statement could end up on the same line.
- **DuckDB: a list, struct or map in the cell viewer is shown as DuckDB writes it.** Before, it was shown as broken JSON.
- **A result you keep on screen while you change the tab's connection still opens its cells the right way.**
- **The grid no longer lets you edit rows as those of another table with the same name.** This could happen when a later statement of the same run renamed or replaced the table, when you rolled back a transaction that had made it, or, on DuckDB, after `USE` with a table of the same name in two schemas. Now such a result is read-only and tells you what to do: run the SELECT again on its own, or write the table with its schema.
- **PostgreSQL, CockroachDB, SQL Server and Oracle: Apply now asks the server whether the table is still the same one.** If another program renamed or replaced it after you ran the SELECT, nothing is written, and you are asked to refresh and run the query again.
- **MySQL, MariaDB, TiDB, SQLite and DuckDB: a refused Apply names the right reason.** When another tab had just renamed or replaced the table, the message could say that the metadata was not loaded yet. It now says what happened and asks you to run the query again. Nothing was written before either.
- **Oracle: a table you make under the name of a public synonym is no longer taken for the synonym's table.** After such a CREATE TABLE, run the SELECT on its own to edit its rows.
- **DuckDB: after `USE`, a table that was made a moment ago in that schema can now be edited**, also when `main` has a table of the same name.
- **MySQL, MariaDB and TiDB: a table that was renamed and created again no longer stays read-only.** In rare cases Querithm missed its primary key and said "has no primary key" until you chose "Full metadata reload". If you have such a table now, choose it once.
- **Expand \* finds a table that has the same name as a type or a function.**
- **CockroachDB, TiDB and MariaDB: rows of a tab that reads an earlier point in time are read-only.** Before, an edit there was compared with old rows.
- **SQLite and DuckDB: two tables whose names differ only in the case of an accented letter (`É` and `é`) are no longer mixed up.**
- **ClickHouse and MySQL: Format keeps the upper and lower case of your table and column names.** Before, a ClickHouse column called `name` could come out as `NAME`, which is another column.
- **Format now reads more scripts:** text written as `n'…'`, Oracle text such as `q'[…]'` over several lines, and quoted names that go over a line end. Before, it refused them.
- **Format understands more operators,** such as `//` in DuckDB and `<->` in Oracle and PostgreSQL extensions, and array slices with spaces like `b[lo : hi]`. Before, it could split an operator in two.
- **MySQL: scripts that change the delimiter with `\d //` now run**, as they do with `DELIMITER //`.
- **MySQL, MariaDB and TiDB: a comment that only some server versions run (`/*!80000 … */`) now reaches the server as you wrote it.** A script that ends a statement inside such a comment is refused, and the message says why.
- **PostgreSQL: you can create routines with a `BEGIN ATOMIC … END` body.**
- **Enter adds a `*` only inside a comment.** Before, it could also add one in a multiplication over two lines.
- **The comment commands leave comments that the server runs alone** (hints and `/*! … */`).
- **After an edit, a click on a change bar opens Compare with server at the right change.** Before, it could open at one beside it.
- **Selecting many lines no longer holds the window when you let go of the mouse.** In our test with 12,000 lines it took 338 to 577 milliseconds, now about 1.
- **A run with thousands of results shows all of them.** Before, the last ones could be missing. If some never arrive, Querithm now says how many.
- **The stacked view opens sooner with thousands of results.** In our test with 20,000 it took about 4 seconds, now less than half a second.
- **CSV and TSV files can be protected against formulas.** A spreadsheet runs a cell that begins with `=` as a formula. With the new option, Querithm writes such text so that it stays text. It is off until you turn it on.
- **JSON export keeps every column, in the order of the grid.** Before, a column named like a number moved to the front, and one named `__proto__` was missing.
- **Exports, Copy, Duplicate and the fill handle keep every byte of a long binary value.** Before, files and copies held only the first 64 bytes, and Duplicate and fill did not take such a value whole. If a file or a copy cannot hold a value whole, Querithm tells you.
- **Grid: cells that you type very quickly are all kept.** Long values can now be set to NULL, Ctrl+0 (set to NULL) also works in an open cell and on whole columns, and Shift+Enter opens the cell viewer.
- **A paste that fails half-way changes nothing.** Before, the first cells could stay changed.
- **PostgreSQL, CockroachDB and ClickHouse: the cell viewer no longer calls an array "Not valid JSON".**
- **SQL Server: an edit with a binary value that the grid shows shortened now says so.** Before, the message called the value itself not valid.
- **With many result sets, the chosen one stays in view.** Before, it could end up just outside the row of results.
- **The Dependencies dialog shows each dependency's note.**

Connections, import and compare

- **PostgreSQL and CockroachDB: Test connection lists the databases even when your login may not open the one you typed.**
- **SSH: when the SSH server cannot reach the database's address, every database now gives the same clear message.** An SSH tunnel closes by itself once no tab uses it, and one SSH server that does not answer no longer holds up the others.
- **Deleting a connection says at once what still uses it.**
- **A server that you disconnect while Querithm asks for its password is no longer connected afterwards.**
- **Schema and data compare: Cancel in the password question now ends it.** Before, the question came back at once.
- **SQL Server and TiDB: the list of databases marks the one you typed also when its upper and lower case differ.**
- **Import: a column of the file goes to the table column with exactly the same name first**, when two names differ only in upper and lower case.
- **MySQL, MariaDB and TiDB: data compare never reads a temporary table in place of the real one.** Before, it could compare the temporary table of a script you ran.
- **PostgreSQL and CockroachDB: Cancel now ends an import that is waiting for the server**, about 2 seconds after you click it.
- **Production safety: a migration script opens only on the database it was written for.** Before, picking another target after the compare opened the old script on the new target. The button now says to compare again.
- **Schema compare: foreign keys and views around a table that the script leaves as it is are no longer dropped or broken.** A key to a column that will not be there is left out, and the script says so.
- **Schema compare: a view that you did not choose keeps its old form where the new one could not work.** The script also names more of the views that may fail after it.
- **Schema compare, MySQL and TiDB: two column names that differ only in upper and lower case are one column now.**
- **Schema compare, SQL Server: two views whose names differ only in upper and lower case no longer stop the script.**
- **Schema compare, CockroachDB: a computed column stays when a column it reads is renamed.**
- **Schema compare, CockroachDB: a new type for a column in a hash-sharded primary key is refused, with what to do instead.** Before, the script failed on the server.
- **Data compare between two Oracle databases: dates around October 1582 now line up.**
- **Data compare: columns with unusual names such as `id__class` keep their name and their values**, and Cancel closes only the connection that is stuck.
- **Rename, DuckDB: macros that use the old name are updated too**, with their default values.
- **Rename, PostgreSQL: you can rename materialized views.**
- **Rename, ClickHouse: a rename that cannot work is refused before anything changes**, for example of a column in the partition key. Tables that you must check by hand are named.

Activity monitor

- **SQL Server: deadlocks that the server reports together are now counted one by one**, and the message names their databases.
- **SQL Server: when there is no query plan, the monitor says why**: the query may still be being prepared, the server refused to show the plan, or the plan is not there any more.
- **PostgreSQL: deleting a database no longer leaves a gap in the charts.**
- **Restart asks first when you had disconnected from that server**, as a query tab does.
- **Alerts: when two Activity tabs change the same rule at the same moment, both changes are kept.** Before, one of them could take the other back.

Object Explorer and status bar

- **You can now drag a database from the Object Explorer into the editor** to insert its name, as with a table. Before, only tables, columns and similar items could be dragged.
- **The first entry of a table's menu now names the number of rows it really asks for**: "Select top 100" on SQLite, MySQL, TiDB, DuckDB and ClickHouse. It said 1000.
- **A new button in the status bar turns the selection bar on and off**, left of "Engine ready". It is the same setting as Settings › Editor › Show selection actions.
- **In a narrow window the connection's name stays readable longer**: the server address is shortened first, and a long name now ends in "…". Point at it to read it whole.
- **After you close a tab, no scroll bar stays under the tabs when they all fit**, and the number of hidden tabs at the right end is correct. Before, it could show "2" with every tab in view, or leave out a tab that was hidden after you opened a new one.
- **A tab's name no longer has a gap in it.** Before, `all_types` could read "al l_types".
- **Import and Activity monitor say why they cannot open**, also from a shortcut or the command list. Before, they opened and failed afterwards.
- **Cassandra: the Object Explorer, tabs and the top bar now say "keyspace"** instead of "database".
- **SQL Server: opening the CREATE script of a table that was deleted says so.** Before, the script was empty.
- **MySQL, MariaDB, TiDB, DuckDB and SQLite: keys and indexes no longer go missing when a table was replaced while Querithm read the schema.**

Security

- **A password inside an error message is now hidden in many more cases**, also when it has spaces, quotes or signs in it, or when two passwords stand side by side.
- **A password written between dollar quotes is hidden in errors and logs too.**
- **Passwords are now hidden in more places of the query history**, on every database: in an INSERT, in JSON and in a function call, for columns with names such as password, passwd or secret.
- **Passwords typed in more ways are hidden in the history too**, for example in Oracle's `CONNECT user/password`.
- **Production safety: Querithm asks about more statements that a comment, a quote, a number or a `DELIMITER` line used to hide**, also in plans and in compared queries. Before, a DROP behind such a text could run without a question.
- **MySQL and MariaDB: when the connection has a CA file, the server's certificate is checked before your password is sent.**
- **MySQL, TiDB and ClickHouse: the connection dialog now warns that *Require* does not check who receives your password.**
- **Hidden characters in a name are now shown.** The Object Explorer, tabs, top bar, command list, suggestions and tooltips write such a character out, for example `\u200b`, so a name with one no longer looks like the name without it. A few rare characters are not covered yet. Copying the name still gives you the real one.
- **Schema compare refuses more saved schema files that hide another statement**, for example behind a default value or a collation. Before, some ways to hide one on MySQL, MariaDB, TiDB and SQL Server were not noticed, and a few rare ones are still open. Compare only with files you trust, and read a script before you run it.
- **A server name that holds a user name and password (`user:password@server`) is refused.** Before, the password was saved with the connection as plain text. **If you have such a connection, edit it:** enter the name and the password in their own fields and save. Until then the old password stays in Querithm's local file.
