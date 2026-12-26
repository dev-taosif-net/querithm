using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Compare;

/// <summary>
/// The migration script for the checked items of a <see cref="Comparison"/>, in this order:
/// 1 FKs that are removed or touch altered columns · 2 removed modules and dependents of altered columns, dependents
/// first · 3 schemas, extensions, types, sequences · 4 tables (create, alter, drop) · 5 keys, checks, indexes · 6 FKs ·
/// 7 modules in dependency order, including the dependents dropped in 2. The dialect wraps it in one transaction.
/// </summary>
public sealed class MigrationScriptBuilder
{
    readonly Comparison _c;
    readonly ISchemaCompareDialect _d;
    readonly StringComparer _names;
    /// <summary>Column names compare on their own: MySQL never tells them apart by case, its table names it may.</summary>
    readonly StringComparer _columns;
    readonly NamePairComparer _pairs;
    /// <summary>Tables with a column rename that dependents block (SQL Server): their blocking modules go first, like an alter.</summary>
    readonly HashSet<string> _renameBlocked;
    readonly Dictionary<MigrationPhase, List<MigrationStep>> _steps = Enum.GetValues<MigrationPhase>().ToDictionary(p => p, _ => new List<MigrationStep>());
    readonly List<string> _warnings = [];
    readonly List<string> _skipped = [];
    /// <summary>Phase D1: tables rebuilt (SQLite), by their target model.</summary>
    readonly List<ModelTable> _rebuilt = [];
    /// <summary>Chosen tables that stay as they are all the same (a rename the engine refuses, a rebuild that would lose data): the columns they do not get.</summary>
    readonly Dictionary<string, HashSet<string>> _leftOut;

    public MigrationScriptBuilder(Comparison comparison)
    {
        _c = comparison;
        _d = comparison.Dialect;
        _names = _d.Names;
        _columns = _d.ColumnNames;
        _pairs = new NamePairComparer(_names);
        _renameBlocked = new HashSet<string>(_names);
        _leftOut = new Dictionary<string, HashSet<string>>(_names);
    }

    int Major => _c.Target.MajorVersion;

    void Emit(MigrationPhase phase, string? sql, string comment)
    {
        if (!string.IsNullOrWhiteSpace(sql)) _steps[phase].Add(new MigrationStep(phase, sql, comment));
    }

    string Name(string schema, string name) => $"{schema}.{name}";
    string TableId(string schema, string name) => $"{schema}\u0001{name}";
    string TableId(ModelTable t) => TableId(t.Schema, t.Name);

    public SchemaMigrationResult Build(IReadOnlyCollection<string> keys, IReadOnlyList<PossibleRename> renames, bool includeDataLoss, string header)
    {
        var selected = new HashSet<string>(keys, StringComparer.Ordinal);
        var chosen = _c.Items.Where(i => selected.Contains(i.Key) && i.Class != CompareClass.Identical).ToList();
        ComparePair P(CompareItem i) => _c.Pairs[i.Key];

        // ------------------------------------------------------------------ 3. prerequisites
        var drops7 = new List<(string Sql, string Comment)>();
        foreach (var i in chosen.Where(i => i.Kind == CompareObjectKind.Schema))
        {
            if (i.Class == CompareClass.SourceOnly) Emit(MigrationPhase.Prerequisites, _d.CreateSchema(i.Name), $"create schema {i.Name}");
            else drops7.Add((_d.DropSchema(i.Name), $"drop schema {i.Name} (fails unless it is empty)"));
        }
        foreach (var i in chosen.Where(i => i.Kind == CompareObjectKind.Extension))
        {
            if (i.Class == CompareClass.SourceOnly) Emit(MigrationPhase.Prerequisites, _d.CreateExtension(i.Name), $"create extension {i.Name}");
            else drops7.Add((_d.DropExtension(i.Name), $"drop extension {i.Name}"));
        }
        var drops4 = new List<(string Sql, string Comment)>();
        foreach (var i in chosen.Where(i => i.Kind == CompareObjectKind.Type))
        {
            var p = P(i);
            var name = Name(i.Schema, i.Name);
            if (i.Class == CompareClass.SourceOnly) Emit(MigrationPhase.Prerequisites, _d.CreateType((ModelType)p.Source!), $"create type {name}");
            else if (i.Class == CompareClass.TargetOnly) drops4.Add((_d.DropType((ModelType)p.Target!), $"drop type {name}"));
            else
            {
                var (s, t) = ((ModelType)p.Source!, (ModelType)p.Target!);
                if (s.Kind == "enum" && t.Kind == "enum" && SchemaComparer.EnumAppendable(t.Values ?? [], s.Values ?? []))
                {
                    var values = s.Values ?? [];
                    for (var k = 0; k < values.Length; k++)
                        if (!(t.Values ?? []).Contains(values[k], StringComparer.Ordinal))
                            Emit(MigrationPhase.BeforeTransaction, _d.AddEnumValue(s, values[k], k > 0 ? values[k - 1] : null), $"enum {name}: add value {values[k]}");
                }
                else _warnings.Add($"Type {name} changed in a way that cannot be scripted automatically: {i.Note}");
            }
        }
        foreach (var i in chosen.Where(i => i.Kind == CompareObjectKind.Sequence))
        {
            var p = P(i);
            var name = Name(i.Schema, i.Name);
            if (i.Class == CompareClass.SourceOnly) Emit(MigrationPhase.Prerequisites, _d.CreateSequence((ModelSequence)p.Source!), $"create sequence {name}");
            else if (i.Class == CompareClass.TargetOnly) drops4.Add((_d.DropSequence((ModelSequence)p.Target!), $"drop sequence {name}"));
            else Emit(MigrationPhase.Prerequisites, _d.AlterSequence((ModelSequence)p.Target!, (ModelSequence)p.Source!), $"alter sequence {name}");
        }

        // ------------------------------------------------------------------ tables: what changes
        var droppedTables = new HashSet<string>(_names);
        var touched = new Dictionary<string, HashSet<string>>(_names); // table id → target columns dropped / retyped
        var plans = new List<TablePlan>();
        foreach (var i in chosen.Where(i => i.Kind == CompareObjectKind.Table))
        {
            var p = P(i);
            if (i.Class == CompareClass.TargetOnly)
            {
                var t = (ModelTable)p.Target!;
                if (!includeDataLoss) { _skipped.Add($"drop table {Name(t.Schema, t.Name)}"); continue; }
                droppedTables.Add(TableId(t));
                drops4.Insert(0, (_d.DropTable(t), $"drop table {Name(t.Schema, t.Name)} (data loss)"));
                continue;
            }
            if (i.Class == CompareClass.SourceOnly) { plans.Add(new TablePlan((ModelTable)p.Source!, null, null)); continue; }
            var tableRenames = renames.Where(r => r.TableKey == i.Key).ToList();
            if (_d.RebuildsTables && NeedsRebuild(p.Table!))
            {
                // Columns appended where the engine adds them in place (SQLite ADD COLUMN): no copy of the rows.
                var diff = p.Table!;
                if (OnlyAddsColumns(diff) && tableRenames.Count == 0
                    && _d.AddColumnsInPlace((ModelTable)p.Target!, (ModelTable)p.Source!, diff.Added) is { } adds)
                {
                    var t = (ModelTable)p.Target!;
                    // (A NOT NULL column without a constant default is never added in place: SQLite refuses it, so it is rebuilt.)
                    var inPlace = new TablePlan((ModelTable)p.Source!, t, diff);
                    inPlace.After = diff.Added.Concat(t.Columns).Select(c => c.Name).ToHashSet(_columns);
                    for (var k = 0; k < adds.Count; k++) inPlace.Steps.Add((MigrationPhase.Tables, adds[k], $"add column {Name(t.Schema, t.Name)}.{diff.Added[k].Name}"));
                    plans.Add(inPlace);
                    continue;
                }
                if (PlanRebuild((ModelTable)p.Source!, (ModelTable)p.Target!, diff, tableRenames, includeDataLoss, touched) is { } rebuild) plans.Add(rebuild);
                else LeaveOut((ModelTable)p.Source!, (ModelTable)p.Target!);
                continue;
            }
            if (Plan((ModelTable)p.Source!, (ModelTable)p.Target!, p.Table!, tableRenames, includeDataLoss, touched) is { } plan) plans.Add(plan);
            else LeaveOut((ModelTable)p.Source!, (ModelTable)p.Target!);
        }
        var planByTable = plans.Where(x => x.Target != null).ToDictionary(x => TableId(x.Target!), _names);
        var created = plans.Where(x => x.Target == null).Select(x => TableId(x.Source)).ToHashSet(_names);
        var createdTables = plans.Where(x => x.Target == null).ToDictionary(x => TableId(x.Source), x => x.Source, _names);
        // Not a dictionary: a case-sensitive SQL Server database can have two tables whose names are one to the comparer.
        var targetTables = _c.Target.Tables.ToLookup(TableId, _names);

        // A table's columns once the script has run; null for one that neither exists nor is made (said where its key is added).
        HashSet<string>? ColumnsAfter(string id) =>
            createdTables.TryGetValue(id, out var made) ? made.Columns.Select(c => c.Name).ToHashSet(_columns)
            : planByTable.TryGetValue(id, out var its) && its.After != null ? its.After
            : targetTables.Contains(id) ? targetTables[id].SelectMany(x => x.Columns).Select(c => c.Name).ToHashSet(_columns) : null;
        // The column a foreign key needs in the other table and does not find there: its ADD would fail, outside any transaction on some engines.
        string? Missing(ModelFk fk) => ColumnsAfter(TableId(fk.RefSchema, fk.RefTable)) is { } there ? fk.RefColumns.FirstOrDefault(c => !there.Contains(c)) : null;
        string LacksIt(ModelFk fk, string column) => _leftOut.ContainsKey(TableId(fk.RefSchema, fk.RefTable))
            ? $"{Name(fk.RefSchema, fk.RefTable)}.{column}, and that table is left as it is" : $"{Name(fk.RefSchema, fk.RefTable)}.{column}, which is not there after this script";
        // An existing key under the names its columns have after the confirmed renames, on both sides.
        ModelFk Renamed(ModelFk fk, string own)
        {
            string[] Now(string table, string[] columns) => planByTable.TryGetValue(table, out var p) ? [.. columns.Select(c => p.NewNames.GetValueOrDefault(c, c))] : columns;
            return fk with { Columns = Now(own, fk.Columns), RefColumns = Now(TableId(fk.RefSchema, fk.RefTable), fk.RefColumns) };
        }
        // Whether an existing key can stand after the script, under those names: its table, both ends' columns.
        bool Stands(ModelFk fk, string own) => !droppedTables.Contains(TableId(fk.RefSchema, fk.RefTable)) && Renamed(fk, own) is var now
            && Missing(now) == null && (ColumnsAfter(own) is not { } mine || now.Columns.All(mine.Contains));
        // Changed keys that cannot have their new form: the old one is neither dropped nor replaced, where it can stay.
        var kept = new HashSet<ModelFk>(ReferenceEqualityComparer.Instance);
        foreach (var plan in plans)
            foreach (var (from, to) in plan.NewFks)
            {
                var (t, name) = (plan.Source, Name(plan.Target!.Schema, plan.Target.Name));
                if (Missing(to) is not { } column) { plan.Steps.Add((MigrationPhase.Fks, _d.AddFk(t, to), $"add foreign key {to.Name} on {name}")); continue; }
                if (from != null && Stands(from, TableId(plan.Target))) kept.Add(from);
                _warnings.Add($"Foreign key {to.Name} on {name} is {(from == null ? "not added" : kept.Contains(from) ? "left as it is" : "dropped and not added again")}: it references {LacksIt(to, column)}.");
            }

        // ------------------------------------------------------------------ 1. FKs to drop (and re-add in 6)
        var fkReadd = new List<(ModelTable Table, ModelFk Fk)>();
        // Phase D1: where constraints live in the CREATE TABLE (SQLite) there is nothing to drop or add on its own: the guard
        // before the transaction puts foreign keys off and the check at its end verifies them.
        foreach (var t in _d.RebuildsTables ? [] : _c.Target.Tables)
        {
            var id = TableId(t);
            if (droppedTables.Contains(id))
            {
                // Dropped with its table, except a key to another dropped table: that one goes first, so the tables
                // can be dropped in any order.
                foreach (var fk in t.Fks)
                {
                    var refId = TableId(fk.RefSchema, fk.RefTable);
                    if (!_names.Equals(refId, id) && droppedTables.Contains(refId))
                        Emit(MigrationPhase.DropFks, _d.DropConstraint(t, fk.Name), $"drop foreign key {fk.Name} on {Name(t.Schema, t.Name)} (both tables are dropped)");
                }
                continue;
            }
            planByTable.TryGetValue(id, out var plan);
            foreach (var fk in t.Fks)
            {
                var refId = TableId(fk.RefSchema, fk.RefTable);
                var removed = plan != null && (plan.Diff!.Fks.Removed.Contains(fk) || plan.Diff.Fks.Changed.Any(c => c.From == fk)) && !kept.Contains(fk);
                var touchesOwn = touched.TryGetValue(id, out var own) && fk.Columns.Any(own.Contains);
                var touchesRef = touched.TryGetValue(refId, out var other) && fk.RefColumns.Any(other.Contains);
                var refKeyChanges = planByTable.TryGetValue(refId, out var refPlan) && refPlan.KeysChange;
                var refDropped = droppedTables.Contains(refId);
                if (!removed && !touchesOwn && !touchesRef && !refKeyChanges && !refDropped) continue;
                Emit(MigrationPhase.DropFks, _d.DropConstraint(t, fk.Name), $"drop foreign key {fk.Name} on {Name(t.Schema, t.Name)}");
                if (refDropped)
                {
                    if (plan == null) _warnings.Add($"Foreign key {fk.Name} on {Name(t.Schema, t.Name)} references {Name(fk.RefSchema, fk.RefTable)}, which is dropped; the key is dropped too.");
                    continue;
                }
                if (removed) continue;
                // Still wanted: the source's version when the table is being migrated, else the target's own.
                var wanted = plan?.Diff!.Fks.Same.FirstOrDefault(x => x.From == fk).To;
                if (wanted == null || Missing(wanted) != null) wanted = Renamed(fk, id);
                if (Missing(wanted) is { } column)
                {
                    _warnings.Add($"Foreign key {fk.Name} on {Name(t.Schema, t.Name)} is dropped and not added again: it references {LacksIt(wanted, column)}.");
                    continue;
                }
                fkReadd.Add((plan?.Source ?? t, wanted));
            }
        }

        // ------------------------------------------------------------------ 2 / 7. modules
        // Module keys embed names: they compare the way the engine compares names (as the comparison paired them).
        var targetModules = ByKey(_c.Target.Modules);
        var sourceModules = ByKey(_c.Source.Modules);
        var drop = new Dictionary<string, ModelModule>(_names);   // target modules dropped in 2
        var create = new Dictionary<string, ModelModule>(_names); // versions created in 7
        var removedForGood = new HashSet<string>(_names);
        var staying = ModulesOfTablesLeftOut(chosen, targetModules, id => ColumnsAfter(id));
        foreach (var i in chosen.Where(i => i.Kind is CompareObjectKind.View or CompareObjectKind.Function or CompareObjectKind.Procedure or CompareObjectKind.Trigger))
        {
            var p = P(i);
            var s = p.Source as ModelModule;
            var t = p.Target as ModelModule;
            if (s == null) { drop[i.Key] = t!; removedForGood.Add(i.Key); continue; }
            if (staying.TryGetValue(i.Key, out var reason))
            {
                _warnings.Add($"{Name(s.Schema, s.Name)} is {(t == null ? "not created" : "left as it is")}: {reason}.");
                continue;
            }
            if (s.Definition == null) { _warnings.Add($"{Name(s.Schema, s.Name)} is encrypted on the source: it cannot be scripted."); continue; }
            if (_d.NeedsDropBeforeCreate(t, s, Major)) drop[i.Key] = t!;
            create[i.Key] = s;
        }
        // Dependents: modules that would block (or break with) a dropped or altered table or a dropped module.
        bool RefTable(ModelRef r, Func<string, bool> pred) => pred(TableId(r.Schema, r.Name));
        bool Changing(string id) => droppedTables.Contains(id) || touched.ContainsKey(id) || _renameBlocked.Contains(id);
        var back = new List<string>(); // those of them that nobody chose, or that stay as they are: dropped and created again
        for (var changed = true; changed;)
        {
            changed = false;
            var dropped = drop.Values.Select(m => (m.Schema, m.Name)).ToHashSet(_pairs);
            foreach (var (key, m) in targetModules)
            {
                if (drop.ContainsKey(key) || !_d.DependencyBlocks(m)) continue;
                var onTable = m.References.Any(r => RefTable(r, Changing));
                var onModule = m.References.Any(r => dropped.Contains((r.Schema, r.Name)) && !_pairs.Equals((r.Schema, r.Name), (m.Schema, m.Name)));
                if (!onTable && !onModule) continue;
                drop[key] = m;
                changed = true;
                if (!removedForGood.Contains(key) && !create.ContainsKey(key)) back.Add(key);
            }
        }
        BringBack(back, staying.ContainsKey, targetModules, sourceModules, drop, create, droppedTables, id => droppedTables.Contains(id) ? null : ColumnsAfter(id));
        // Modules that do not block a dropped table (not schema-bound on SQL Server) still break with it.
        foreach (var (key, m) in targetModules)
            if (!drop.ContainsKey(key) && m.References.Any(r => droppedTables.Contains(TableId(r.Schema, r.Name))))
                _warnings.Add($"{Name(m.Schema, m.Name)} reads a table that is dropped; it will fail until it is changed or dropped too.");
        foreach (var key in DropOrder(drop))
            Emit(MigrationPhase.DropModules, _d.DropModule(drop[key]), $"drop {drop[key].Kind.ToString().ToLowerInvariant()} {Name(drop[key].Schema, drop[key].Name)}");

        // ------------------------------------------------------------------ 4 / 5 / 6. tables
        foreach (var plan in plans)
        {
            if (plan.Target == null)
            {
                var t = plan.Source;
                var name = Name(t.Schema, t.Name);
                Emit(MigrationPhase.Tables, _d.CreateTable(t), $"create table {name}");
                foreach (var ix in t.Indexes) Emit(MigrationPhase.Keys, _d.CreateIndex(t, ix), $"create index {ix.Name} on {name}");
                foreach (var fk in t.Fks)
                {
                    var refId = TableId(fk.RefSchema, fk.RefTable);
                    if (!created.Contains(refId) && !_c.Target.Tables.Any(x => _names.Equals(TableId(x), refId)))
                        _warnings.Add($"Foreign key {fk.Name} on {name} references {Name(fk.RefSchema, fk.RefTable)}, which is not in the target and not selected.");
                    if (!_d.RebuildsTables && Missing(fk) is { } column)
                    {
                        _warnings.Add($"Foreign key {fk.Name} on {name} is not added: it references {LacksIt(fk, column)}.");
                        continue;
                    }
                    if (!_d.RebuildsTables) Emit(MigrationPhase.Fks, _d.AddFk(t, fk), $"add foreign key {fk.Name} on {name}");
                }
                continue;
            }
            foreach (var (phase, sql, comment) in plan.Steps) Emit(phase, sql, comment);
        }
        foreach (var (t, fk) in fkReadd) Emit(MigrationPhase.Fks, _d.AddFk(t, fk), $"re-add foreign key {fk.Name} on {Name(t.Schema, t.Name)}");
        foreach (var (sql, comment) in drops4) Emit(MigrationPhase.Tables, sql, comment);

        // ------------------------------------------------------------------ 7. modules, dependencies first
        foreach (var key in CreateOrder(create))
        {
            var m = create[key];
            Emit(MigrationPhase.Modules, _d.CreateModule(m, Major), $"{(targetModules.ContainsKey(key) && !drop.ContainsKey(key) ? "alter" : "create")} {m.Kind.ToString().ToLowerInvariant()} {Name(m.Schema, m.Name)}");
        }
        foreach (var (key, m) in targetModules)
        {
            if (drop.ContainsKey(key) || create.ContainsKey(key) || !m.References.Any(r => RefTable(r, id => touched.ContainsKey(id)))) continue;
            Emit(MigrationPhase.Modules, _d.RefreshModule(m), $"refresh {Name(m.Schema, m.Name)} (its tables changed)");
        }
        foreach (var (sql, comment) in drops7) Emit(MigrationPhase.Modules, sql, comment);

        // Phase D1: constraints live in the CREATE TABLE, so a kept table's foreign key to a dropped table stays in it.
        if (_d.RebuildsTables)
            foreach (var t in _c.Target.Tables.Where(x => !droppedTables.Contains(TableId(x))))
                // A rebuilt table keeps the source's keys, not the target's.
                foreach (var fk in (_rebuilt.Contains(t) ? _c.Source.Tables.First(x => _names.Equals(TableId(x), TableId(t))).Fks : t.Fks)
                             .Where(f => droppedTables.Contains(TableId(f.RefSchema, f.RefTable))))
                    _warnings.Add($"Foreign key {fk.Name} on {Name(t.Schema, t.Name)} references {Name(fk.RefSchema, fk.RefTable)}, which is dropped: the check before COMMIT fails if a row uses it, and new rows that set it fail after.");

        // Phase D1: a script that rebuilds or drops tables runs with foreign keys off (dropping a table would otherwise
        // cascade into, or be refused by, the tables that reference it) and checks them before it commits.
        if (_d.RebuildsTables && (_rebuilt.Count > 0 || droppedTables.Count > 0))
        {
            Emit(MigrationPhase.BeforeTransaction, _d.RebuildGuard, "foreign keys off while tables are rebuilt or dropped (no effect inside a transaction)");
            var check = ForeignKeyCheckTables(droppedTables, created);
            var existing = new HashSet<string>(_c.Target.Tables.Select(t => t.Name), _names);
            if (check.Count > 0 && _d.ForeignKeyCheck(check, existing) is { } fk)
            {
                // First in the transaction: the counts the file had before any change.
                Emit(MigrationPhase.DropFks, fk.Before, $"count the foreign keys that do not match in {string.Join(", ", check)}, before any change");
                Emit(MigrationPhase.Modules, fk.After, $"check that no foreign key of {string.Join(", ", check)} stopped matching");
            }
        }

        var steps = _steps.OrderBy(kv => kv.Key).SelectMany(kv => kv.Value).ToList();
        var fullHeader = header;
        if (_skipped.Count > 0) fullHeader += "\n-- Not included (data loss; tick \"Include data-loss changes\" to add them):\n" + string.Join("\n", _skipped.Select(s => $"--   {CommentText.Safe(s)}"));
        if (_warnings.Count > 0) fullHeader += "\n-- Review:\n" + string.Join("\n", _warnings.Select(s => $"--   {CommentText.Safe(s)}"));
        return new SchemaMigrationResult
        {
            Sql = steps.Count == 0 ? fullHeader + "\n\n-- Nothing to change.\n" : _d.Wrap(steps, fullHeader),
            Statements = steps.Count, Warnings = _warnings.ToArray(), Skipped = _skipped.ToArray(), Transactional = _d.TransactionalDdl,
        };
    }

    // ---------------------------------------------------------------------------------------------- one table

    sealed record TablePlan(ModelTable Source, ModelTable? Target, TableDiff? Diff)
    {
        public List<(MigrationPhase Phase, string? Sql, string Comment)> Steps { get; } = [];
        /// <summary>The primary key or a unique key changes: FKs that reference this table are dropped and re-added around it.</summary>
        public bool KeysChange { get; set; }
        /// <summary>Confirmed renames, old name → new name.</summary>
        public Dictionary<string, string> NewNames { get; set; } = [];
        /// <summary>The table's columns after these steps; null for a new table, which has the source's.</summary>
        public HashSet<string>? After { get; set; }
        /// <summary>Foreign keys to add, with the one each replaces: added once every table is planned, when it is known what they can reference.</summary>
        public List<(ModelFk? From, ModelFk To)> NewFks { get; } = [];
    }

    /// <summary>A chosen table whose steps cannot run: the columns it would have got are remembered for what names them.</summary>
    void LeaveOut(ModelTable source, ModelTable target) =>
        _leftOut[TableId(target)] = source.Columns.Select(c => c.Name).Where(n => !target.Columns.Any(c => _columns.Equals(c.Name, n))).ToHashSet(_columns);

    /// <summary>
    /// Chosen views and routines that read a column which a table left as it is does not get, and those that read one of them that is not
    /// there: created, they would fail (or, on SQLite, replace one that works). By module key, with the reason. Where another object they
    /// read may be the one with a column of that name, they are created and the script says so.
    /// </summary>
    Dictionary<string, string> ModulesOfTablesLeftOut(List<CompareItem> chosen, Dictionary<string, ModelModule> inTarget, Func<string, HashSet<string>?> columnsAfter)
    {
        var staying = new Dictionary<string, string>(_names);
        if (_leftOut.Count == 0) return staying;
        var modules = chosen.Where(i => i.Kind is CompareObjectKind.View or CompareObjectKind.Function or CompareObjectKind.Procedure or CompareObjectKind.Trigger)
            .Select(i => (i.Key, Module: _c.Pairs[i.Key].Source as ModelModule)).Where(x => x.Module?.Definition != null).ToList();
        foreach (var (key, m) in modules)
        {
            if (ReadsGone(m!, _leftOut.GetValueOrDefault, columnsAfter) is not { } lacks) continue;
            if (lacks.Certain) staying[key] = $"it reads {lacks.Table}.{lacks.Column}, and that table is left as it is";
            else _warnings.Add($"{Name(m!.Schema, m.Name)} fails if its {lacks.Column} is the one of {lacks.Table}, which is left as it is.");
        }
        for (var more = staying.Count > 0; more;)
        {
            more = false;
            foreach (var (key, m) in modules)
            {
                if (staying.ContainsKey(key)) continue;
                var missing = modules.FirstOrDefault(x => staying.ContainsKey(x.Key) && !inTarget.ContainsKey(x.Key)
                    && m!.References.Any(r => _pairs.Equals((r.Schema, r.Name), (x.Module!.Schema, x.Module.Name)))).Module;
                if (missing == null) continue;
                staying[key] = $"it reads {Name(missing.Schema, missing.Name)}, which is not created";
                more = true;
            }
        }
        foreach (var (key, m) in modules)
            if (!staying.ContainsKey(key) && modules.FirstOrDefault(x => staying.ContainsKey(x.Key)
                    && m!.References.Any(r => _pairs.Equals((r.Schema, r.Name), (x.Module!.Schema, x.Module.Name)))).Module is { } old)
                _warnings.Add($"{Name(m!.Schema, m.Name)} fails if it needs the new form of {Name(old.Schema, old.Name)}, which is left as it is.");
        return staying;
    }

    /// <summary>
    /// Dropped only because something under them changes, these come back: in the source's form, which is what their tables become, or
    /// in their own where the source's needs more than there is then (a table left as it is or not chosen, a view that comes back as it
    /// was). One goes back to its own form only where that leaves less that fails, those that read it counted too, and what may still
    /// fail is said.
    /// </summary>
    void BringBack(List<string> back, Func<string, bool> stays, Dictionary<string, ModelModule> inTarget, Dictionary<string, ModelModule> inSource,
        Dictionary<string, ModelModule> drop, Dictionary<string, ModelModule> create, HashSet<string> droppedTables, Func<string, HashSet<string>?> columnsAfter)
    {
        if (back.Count == 0) return;
        const int fails = 1000, mayFail = 1;
        var isBack = back.ToHashSet(_names);
        var asItWas = back.Where(k => stays(k) || inSource.GetValueOrDefault(k)?.Definition == null).ToHashSet(_names);
        ModelModule Form(string key) => asItWas.Contains(key) ? inTarget[key] : inSource[key];
        bool GoesWithItsTable(ModelModule m) => m.References.Any(r => droppedTables.Contains(TableId(r.Schema, r.Name)));
        // What stands under a key once the script has run, null for nothing.
        ModelModule? There(string key) => create.TryGetValue(key, out var made) ? made
            : isBack.Contains(key) ? Form(key) is { Definition: not null } m && !GoesWithItsTable(m) ? m : null
            : drop.ContainsKey(key) ? null : inTarget.GetValueOrDefault(key);

        var texts = new Dictionary<ModelModule, string?>(ReferenceEqualityComparer.Instance);
        string? Text(ModelModule m) => texts.TryGetValue(m, out var text) ? text : texts[m] = m.Definition == null ? null : _d.NormalizeBody(m.Definition);
        var tables = new Dictionary<string, HashSet<string>?>(_names);
        HashSet<string>? ColumnsThen(string id) => tables.TryGetValue(id, out var there) ? there : tables[id] = columnsAfter(id);
        // By name, as a reference has it. Nothing reads a trigger, and PostgreSQL's are often named like the function they call.
        ILookup<(string, string), string> Names(Dictionary<string, ModelModule> side) => side.Where(x => x.Value.Kind != ModuleKind.Trigger).ToLookup(x => (x.Value.Schema, x.Value.Name), x => x.Key, _pairs);
        var (ownKeys, sourceKeys) = (Names(inTarget), Names(inSource));
        // What is a table on one side may be a view on the other.
        bool ModuleThen(ModelRef r) => ownKeys[(r.Schema, r.Name)].Any(k => isBack.Contains(k) || !drop.ContainsKey(k)) || sourceKeys[(r.Schema, r.Name)].Any(create.ContainsKey);
        var (ownLacks, sourceLacks) = (Lacks(_c.Target.Tables, ColumnsThen, ModuleThen), Lacks(_c.Source.Tables, ColumnsThen, ModuleThen));

        // How sure a form is to fail (each doubt counts), and the first reason.
        (int Cost, string? Why) Trouble(ModelModule m, bool own)
        {
            var name = Name(m.Schema, m.Name);
            var lacks = own ? ownLacks(m) : sourceLacks(m);
            if (lacks is { Certain: true } l) return (fails, $"{name} fails after this script: it reads {l.Table}{(l.Column == null ? "" : "." + l.Column)}, which is not there then.");
            var (cost, why) = lacks is { } maybe ? (mayFail, $"{name} fails if its {maybe.Column} is the one of {maybe.Table}, which does not have it after this script.") : (0, (string?)null);
            foreach (var r in m.References)
            {
                var read = Read(m, r, own);
                if (read.Cost == fails) return read;
                cost += read.Cost;
                why ??= read.Why;
            }
            return (cost, why);
        }
        // The same for one module it reads.
        (int Cost, string? Why) Read(ModelModule m, ModelRef r, bool own)
        {
            var (name, reads) = (Name(m.Schema, m.Name), Name(r.Schema, r.Name));
            var (side, keys) = own ? (inTarget, ownKeys) : (inSource, sourceKeys);
            var read = keys[(r.Schema, r.Name)].Where(k => !ReferenceEquals(side[k], m)).ToList(); // more than one: a routine's overloads
            if (read.Count == 0) return (0, null);
            if (read.TrueForAll(k => There(k) == null)) return ColumnsThen(TableId(r.Schema, r.Name)) != null ? (0, null) : (fails, $"{name} fails after this script: it reads {reads}, which is not there then.");
            if (!read.Exists(k => There(k) is not { } then || Text(then) != Text(side[k]))) return (0, null);
            return (mayFail, own ? $"{name} comes back as it was, and fails if it needs the old form of {reads}, which this script changes."
                : $"{name} fails if it needs the new form of {reads}, which {(read.Exists(isBack.Contains) ? "comes back" : "stays")} as it was.");
        }

        var readers = new Dictionary<(string, string), HashSet<string>>(_pairs);
        void AddReader(string key, ModelModule? m)
        {
            foreach (var r in m?.References ?? []) (readers.TryGetValue((r.Schema, r.Name), out var by) ? by : readers[(r.Schema, r.Name)] = new HashSet<string>(_names)).Add(key);
        }
        foreach (var (key, m) in create) AddReader(key, m);
        foreach (var key in back) { AddReader(key, inTarget[key]); AddReader(key, inSource.GetValueOrDefault(key)); }
        IEnumerable<string> ReadersOf(string key) => inTarget[key].Kind != ModuleKind.Trigger && readers.TryGetValue((inTarget[key].Schema, inTarget[key].Name), out var by) ? by : [];
        // An encrypted module has no form of its own to go back to, nor has one that would go with a dropped table.
        bool MayGoBack(string key) => isBack.Contains(key) && !asItWas.Contains(key) && inTarget[key] is { Definition: not null } own && !GoesWithItsTable(own);
        var costs = new Dictionary<string, int>(_names); // of the forms as they are chosen now
        int Weigh(string key) => (create.TryGetValue(key, out var made) ? Trouble(made, own: false) : Trouble(Form(key), asItWas.Contains(key))).Cost;
        int Cost(string key) => costs.TryGetValue(key, out var cost) ? cost : costs[key] = Weigh(key);
        bool Better(IReadOnlyCollection<string> keys)
        {
            var counted = keys.Concat(keys.SelectMany(ReadersOf)).ToHashSet(_names); // no other's cost can change
            var before = counted.Sum(Cost);
            asItWas.UnionWith(keys);
            var then = counted.Select(k => (Key: k, Cost: Weigh(k))).ToList();
            if (then.Sum(x => x.Cost) < before)
            {
                foreach (var (key, cost) in then) costs[key] = cost;
                return true;
            }
            asItWas.ExceptWith(keys);
            return false;
        }
        // Ends: each turn that goes on has put at least one more back in its own form.
        for (var more = true; more;)
        {
            more = false;
            var tried = new HashSet<string>(_names); // in a group that did not help: a part of it is not tried by itself, or a long chain would take its length squared
            foreach (var key in back)
            {
                if (!MayGoBack(key) || Cost(key) == 0) continue;
                if (Better([key])) { more = true; continue; }
                if (tried.Contains(key)) continue;
                var all = new List<string> { key }; // with those that read it, which then need its old form
                var seen = new HashSet<string>(all, _names);
                for (var i = 0; i < all.Count; i++) all.AddRange(ReadersOf(all[i]).Where(k => MayGoBack(k) && seen.Add(k)));
                if (all.Count > 1 && Better(all)) more = true;
                else tried.UnionWith(all);
            }
        }

        // One that stays as it is was named to those that read it, unless it is gone in the end.
        foreach (var (_, m) in create)
            if (m.References.Where(r => sourceKeys[(r.Schema, r.Name)].Any(k => isBack.Contains(k) && (!stays(k) || There(k) == null))).Select(r => Read(m, r, own: false).Why).FirstOrDefault(why => why != null) is { } reason)
                _warnings.Add(reason);
        var again = new List<(string Key, ModelModule Form)>();
        foreach (var key in back)
        {
            var m = Form(key);
            var name = Name(m.Schema, m.Name);
            // A module of a table (or reading one) that is dropped goes with it: created again it would fail on it.
            if (GoesWithItsTable(m)) { _warnings.Add($"{name} uses a table that is dropped: it is dropped too."); continue; }
            if (m.Definition == null) { _warnings.Add($"{name} depends on a changed object but is encrypted: it is dropped and cannot be recreated."); continue; }
            again.Add((key, m));
            _warnings.Add($"{name} depends on a changed object: it is dropped and recreated.");
            if (Trouble(m, asItWas.Contains(key)).Why is { } why) _warnings.Add(why);
        }
        foreach (var (key, m) in again) create[key] = m;
    }

    /// <summary>What a module reads in these tables that is not there after the script, kept per module; no column where the whole table is not.</summary>
    Func<ModelModule, (string Table, string? Column, bool Certain)?> Lacks(IEnumerable<ModelTable> tables, Func<string, HashSet<string>?> columnsAfter, Func<ModelRef, bool> moduleThen)
    {
        var had = tables.ToLookup(TableId, _names);
        var gone = new Dictionary<string, string[]>(_names);
        string[] Gone(string id) => gone.TryGetValue(id, out var columns) ? columns
            : gone[id] = columnsAfter(id) is { } there ? [.. had[id].SelectMany(t => t.Columns).Select(c => c.Name).Where(c => !there.Contains(c))] : [];
        var known = new Dictionary<ModelModule, (string, string?, bool)?>(ReferenceEqualityComparer.Instance);
        return m => known.TryGetValue(m, out var lacks) ? lacks
            : known[m] = m.References.FirstOrDefault(r => TableId(r.Schema, r.Name) is var id && had.Contains(id) && columnsAfter(id) == null && !moduleThen(r)) is { } absent
                ? (Name(absent.Schema, absent.Name), null, true) : ReadsGone(m, Gone, columnsAfter);
    }

    /// <summary>
    /// The first column that is gone which a module reads, by the table that had it: a certain one where there is one (nothing else the
    /// module reads can have a column of that name), else one that may be another table's. Null when it reads none.
    /// </summary>
    (string Table, string? Column, bool Certain)? ReadsGone(ModelModule m, Func<string, IReadOnlyCollection<string>?> gone, Func<string, HashSet<string>?> columnsAfter)
    {
        (string, string?, bool)? maybe = null;
        foreach (var r in m.References)
        {
            var id = TableId(r.Schema, r.Name);
            foreach (var column in gone(id) ?? [])
            {
                if (ReadsColumn(m, r.Name, column) is not { } sure) continue;
                if (sure && m.References.All(o => _names.Equals(TableId(o.Schema, o.Name), id) || columnsAfter(TableId(o.Schema, o.Name)) is { } others && !others.Contains(column)))
                    return (Name(r.Schema, r.Name), column, true);
                maybe ??= (Name(r.Schema, r.Name), column, false);
            }
        }
        return maybe;
    }

    /// <summary>Not ToDictionary: a case-sensitive SQL Server database can have two views whose names are one to the comparer; the first counts.</summary>
    Dictionary<string, ModelModule> ByKey(IEnumerable<ModelModule> modules)
    {
        var map = new Dictionary<string, ModelModule>(_names);
        foreach (var m in modules) map.TryAdd(SchemaComparer.ModuleKey(m), m);
        return map;
    }

    /// <summary>Whether an expression or a definition names a column, read on the dialect's tokens and never as text.</summary>
    bool Reads(string? expression, string column) => expression != null && _d.RenameIdentifier(expression, column, column + "_q") != expression;

    /// <summary>
    /// Whether a module reads a column of this name: null when it does not, false when the name may be one it gives itself. A view gives
    /// the names in front of its first AS (its own, its column list), those after an AS, and one straight after a qualified column
    /// (`a.x total`); read again (ORDER BY total), such a name may be either. Behind the table's own name or alias it is the column.
    /// </summary>
    bool? ReadsColumn(ModelModule m, string table, string column)
    {
        const string mark = "querithm__mark";
        if (m.Definition == null || (column.AsSpan().IndexOfAny("\"'`]") < 0 && !m.Definition.Contains(column, StringComparison.OrdinalIgnoreCase))) return null;
        var marked = _d.RenameIdentifier(m.Definition, column, mark);
        if (marked == m.Definition) return null;
        var tokens = _d.CodeTokens(marked);
        string Bare(int i) => i >= 0 && i < tokens.Count ? tokens[i].Trim('"', '[', ']', '`') : "";
        bool Is(int i, params ReadOnlySpan<string> words)
        {
            if (i < 0 || i >= tokens.Count) return false;
            foreach (var word in words) if (tokens[i].Equals(word, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        var (gives, hits) = (false, new List<int>());
        var from = 0;
        if (m.Kind is ModuleKind.View or ModuleKind.MaterializedView) while (from < tokens.Count && !Is(from, "AS")) from++;
        for (var i = from; i < tokens.Count; i++)
        {
            if (!tokens[i].Contains(mark, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Bare(i).Equals(mark, StringComparison.OrdinalIgnoreCase)) return true; // a routine's whole body in one token
            if (Is(i - 1, "AS") || (Is(i - 2, ".") && !Is(i - 1, "."))) gives = true;
            else hits.Add(i);
        }
        if (hits.Count == 0) return null;
        HashSet<string>? named = null; // the table's name, and what stands behind it: its alias
        bool OfTheTable(string qualifier)
        {
            if (named != null) return named.Contains(qualifier);
            named = new HashSet<string>(_names) { table };
            for (var i = 0; i < tokens.Count; i++) if (_names.Equals(Bare(i), table)) named.Add(Bare(Is(i + 1, "AS") ? i + 2 : i + 1));
            return named.Contains(qualifier);
        }
        // Behind a bracket it may be an alias (`max(x) total`), behind FROM a table of that name.
        return hits.Exists(i => Is(i - 1, ".") ? !gives || OfTheTable(Bare(i - 2)) : !gives && !Is(i - 1, ")", "FROM", "JOIN"));
    }

    /// <summary>Null when a confirmed rename cannot run: every later step names the column by its new name, so the whole table is left as it is.</summary>
    TablePlan? Plan(ModelTable s, ModelTable t, TableDiff original, List<PossibleRename> renames, bool includeDataLoss, Dictionary<string, HashSet<string>> touchedByTable)
    {
        var plan = new TablePlan(s, t, original);
        var name = Name(t.Schema, t.Name);
        var d = original;
        void Step(MigrationPhase phase, string? sql, string comment) => plan.Steps.Add((phase, sql, comment));

        var dropped = d.Dropped.ToList();
        var added = d.Added.ToList();
        var altered = d.Altered.ToList();
        // A key the engine keeps as it is (TiDB's clustered keys): its columns can neither go nor be made again. Where one is
        // computed, the server also refuses every change of a column it reads, a rename or a default included, through
        // other computed columns too (3108, 3106, 8200; measured on TiDB 8.5.8): `read` stays exactly as it is.
        var keyStays = _d.KeyChangeRefusal(t.PrimaryKey, s.PrimaryKey) != null;
        var fixedKeys = keyStays && !_d.ReplacesPrimaryKeyInPlace && t.PrimaryKey is { } fixedKey
            ? t.Columns.Where(c => c.Computed != null && fixedKey.Columns.Contains(c.Name, _columns)).ToList() : [];
        var read = new HashSet<string>(_columns);
        for (var open = new Queue<ModelColumn>(fixedKeys); open.TryDequeue(out var c);)
            foreach (var u in t.Columns.Where(x => (c.Uses ?? []).Contains(x.Name, _columns)))
                if (read.Add(u.Name)) open.Enqueue(u);
        string StaysFor() => $"the primary key column {string.Join(", ", fixedKeys.Select(k => k.Name))} is computed from it, and that key cannot be changed";
        // Confirmed renames: the target column keeps its data under the new name. The renames run after what blocks
        // them is out of the way, and before anything that names the column by its new name.
        var renameSteps = new List<(string Sql, string Comment)>();
        var renamedFrom = new HashSet<string>(_columns); // target names
        var renamedTo = new HashSet<string>(_columns);
        var newNames = new Dictionary<string, string>(_columns); // old → new name of a renamed column
        foreach (var r in renames)
        {
            var oldCol = dropped.FirstOrDefault(c => _columns.Equals(c.Name, r.From));
            var newCol = added.FirstOrDefault(c => _columns.Equals(c.Name, r.To));
            if (oldCol == null || newCol == null) continue;
            if (read.Contains(oldCol.Name))
            {
                _warnings.Add($"{name} is left as it is: {oldCol.Name} cannot be renamed to {newCol.Name}, because {StaysFor()}.");
                return null;
            }
            dropped.Remove(oldCol);
            added.Remove(newCol);
            renameSteps.Add((_d.RenameColumn(t, oldCol.Name, newCol.Name), $"rename column {name}.{oldCol.Name} to {newCol.Name}"));
            renamedFrom.Add(oldCol.Name);
            renamedTo.Add(newCol.Name);
            newNames[oldCol.Name] = newCol.Name;
            var after = oldCol with { Name = newCol.Name };
            if (after with { DefaultName = newCol.DefaultName, DefaultSystemNamed = newCol.DefaultSystemNamed } != newCol) altered.Add((after, newCol));
        }

        if (!includeDataLoss)
        {
            foreach (var c in dropped) _skipped.Add($"drop column {name}.{c.Name}");
            dropped.Clear();
        }
        foreach (var c in dropped.Where(c => read.Contains(c.Name)).ToList())
        {
            _warnings.Add($"{name}.{c.Name} is not dropped: {StaysFor()}.");
            dropped.Remove(c);
        }
        // Columns whose change needs the column dropped and added (computed ones), refused, or held back (data loss).
        var replace = new List<(ModelColumn From, ModelColumn To)>();
        var alter = new List<(ModelColumn From, ModelColumn To)>();
        // The target's key under the confirmed renames' new names, as `was` names its column below.
        var keyed = t.PrimaryKey is { } tk ? t with { PrimaryKey = tk with { Columns = tk.Columns.Select(c => newNames.GetValueOrDefault(c, c)).ToArray() } } : t;
        // Computed key columns where a key changes only in place (CockroachDB): they cannot be dropped and added again, so
        // what they read keeps its type and stays; its rename, nullability, default and visibility change under them, and a
        // rename rewrites their expression on the server (measured v26.2.13).
        var computedKeys = _d.ReplacesPrimaryKeyInPlace && t.PrimaryKey is { } held
            ? t.Columns.Where(c => c.Computed != null && held.Columns.Contains(c.Name, _columns)).ToList() : [];
        // Whether two computed columns have one expression, the confirmed renames aside.
        bool SameExpression(ModelColumn was, ModelColumn now) => was.Computed != null && now.Computed != null
            && _d.NormalizeExpression(newNames.Aggregate(was.Computed, (e, r) => _d.RenameIdentifier(e, r.Key, r.Value))) == _d.NormalizeExpression(now.Computed);
        // The computed key column that reads a target column, by the name that column has after the confirmed renames.
        ModelColumn? KeyReading(string column) => computedKeys.FirstOrDefault(k => (k.Uses ?? []).Any(u => _columns.Equals(newNames.GetValueOrDefault(u, u), column)));
        // One goes only after a new key took over from it (below), with the computed key column that reads it.
        foreach (var c in dropped.Where(c => computedKeys.Any(k => (k.Uses ?? []).Contains(c.Name, _columns) && (s.PrimaryKey == null || !dropped.Contains(k)))).ToList())
        {
            _warnings.Add($"{name}.{c.Name} is not dropped: the primary key column {KeyReading(c.Name)!.Name} is computed from it.");
            dropped.Remove(c);
        }
        // Computed columns whose own expression stays (CockroachDB): the server rewrites it with a confirmed rename, and changes
        // nullability and visibility in place, so the column stays too, unless one it reads is dropped, retyped or made again.
        var following = new List<(ModelColumn From, ModelColumn To)>();
        foreach (var (was, now) in altered)
        {
            if (read.Contains(was.Name))
            {
                _warnings.Add($"{name}.{now.Name} is not changed: {StaysFor()}.");
                continue;
            }
            if (computedKeys.Any(k => _columns.Equals(newNames.GetValueOrDefault(k.Name, k.Name), was.Name)))
            {
                // Only the confirmed renames differ: the server rewrites the expression with them.
                if (SameExpression(was, now) && was with { Computed = now.Computed, Uses = now.Uses } == now) continue;
                _warnings.Add($"{name}.{now.Name} is computed and part of the primary key, so it cannot be dropped and added again: its definition is unchanged.");
                continue;
            }
            if (KeyReading(was.Name) is { } reader
                && (now.Computed != null || SchemaComparer.TypeChanged(was, now) || !string.Equals(was.Collation, now.Collation, StringComparison.OrdinalIgnoreCase)))
            {
                _warnings.Add($"{name}.{now.Name} is not changed to {now.Type}{(now.Computed != null ? " (computed)" : "")}: the primary key column {reader.Name} is computed from it, and neither can be dropped and added again.");
                continue;
            }
            if (_d.AltersComputedInPlace && SameExpression(was, now) && was with { Computed = now.Computed, Uses = now.Uses, Nullable = now.Nullable, Hidden = now.Hidden } == now)
            {
                following.Add((was, now));
                if (was.Nullable != now.Nullable || was.Hidden != now.Hidden) alter.Add((was with { Computed = now.Computed, Uses = now.Uses }, now));
                if (was.Nullable && !now.Nullable) _warnings.Add($"{name}.{now.Name} becomes NOT NULL: the script fails if it holds NULLs.");
                continue;
            }
            if (was.Computed != null || now.Computed != null)
            {
                // A plain key column that becomes computed (computedKeys holds only those computed already), and any column of
                // a key the engine cannot drop and add (TiDB's clustered keys): the column cannot go without it.
                if ((_d.ReplacesPrimaryKeyInPlace || keyStays) && keyed.PrimaryKey?.Columns.Contains(was.Name, _columns) == true)
                {
                    _warnings.Add($"{name}.{now.Name} {(was.Computed == null ? "becomes computed and is" : now.Computed == null ? "is no longer computed and is" : "is computed and")} part of the primary key, so it cannot be dropped and added again: its definition is unchanged.");
                    continue;
                }
                if (was.Computed == null && !includeDataLoss) { _skipped.Add($"make {name}.{now.Name} computed (its stored values are lost)"); continue; }
                replace.Add((was, now));
                continue;
            }
            if (_d.AlterColumnRefusal(keyed, was, now) is { } why) { _warnings.Add($"{name}: {why}."); continue; }
            if (SchemaComparer.TypeChanged(was, now) && !includeDataLoss) { _skipped.Add($"change {name}.{now.Name} from {was.Type} to {now.Type}"); continue; }
            if (was.Nullable && !now.Nullable) _warnings.Add($"{name}.{now.Name} becomes NOT NULL: the script fails if it holds NULLs.");
            alter.Add((was, now));
        }

        // Target columns whose dependents must go first: dropped, replaced, and (where the engine needs it) altered.
        var touched = new HashSet<string>(_columns);
        foreach (var c in dropped) touched.Add(c.Name);
        foreach (var (f, _) in replace) touched.Add(f.Name);
        foreach (var (f, to) in alter)
            if (SchemaComparer.TypeChanged(f, to) || !string.Equals(f.Collation, to.Collation, StringComparison.OrdinalIgnoreCase) ||
                (_d.AlterTypeNeedsDependentsDropped && _d.AlterColumn(t, f, to).Length > 0))
                touched.Add(f.Name);
        // Renamed columns whose dependents block the rename (SQL Server): computed columns, checks and filtered indexes
        // that use them go and come back, and schema-bound modules on the table are handled like for an alter.
        var renameBlocks = _d.RenameColumnNeedsDependentsDropped ? renamedFrom : new HashSet<string>(_columns);
        if (renameBlocks.Count > 0) _renameBlocked.Add(TableId(t));
        // Computed columns that read a touched column block its change on both engines: drop and re-add them too.
        for (var more = true; more;)
        {
            more = false;
            foreach (var f in following.Where(f => (f.From.Uses ?? []).Any(u => touched.Contains(u) || touched.Contains(newNames.GetValueOrDefault(u, u)))).ToList())
            {
                following.Remove(f);
                alter.RemoveAll(a => ReferenceEquals(a.To, f.To));
                replace.Add(f);
                touched.Add(f.From.Name);
                more = true;
            }
            foreach (var c in t.Columns)
            {
                if (following.Any(f => _columns.Equals(f.From.Name, newNames.GetValueOrDefault(c.Name, c.Name)))) continue; // above
                if (c.Computed == null || touched.Contains(c.Name) || computedKeys.Contains(c) || !(c.Uses ?? []).Any(u => touched.Contains(u) || renameBlocks.Contains(u))) continue;
                var wanted = s.Columns.FirstOrDefault(x => _columns.Equals(x.Name, c.Name));
                if (wanted == null) continue; // dropped anyway
                replace.RemoveAll(r => _columns.Equals(r.From.Name, c.Name));
                replace.Add((c, wanted));
                touched.Add(c.Name);
                more = true;
            }
        }
        if (touched.Count > 0) touchedByTable[TableId(t)] = touched;
        // Dropping a column takes its indexes and checks with it on every engine; retyping one needs them out of the way on SQL Server.
        var rebuilt = new HashSet<string>(dropped.Select(c => c.Name).Concat(replace.Select(r => r.From.Name)), _columns);
        bool Touches(IEnumerable<string>? cols) =>
            cols != null && cols.Any(c => rebuilt.Contains(c) || (_d.AlterTypeNeedsDependentsDropped && touched.Contains(c)));
        var blockers = rebuilt.Concat(_d.AlterTypeNeedsDependentsDropped ? touched : []).Concat(renameBlocks).ToHashSet(_columns);
        bool CheckTouches(ModelCheck c) => Touches(c.Columns) || (c.Columns ?? []).Any(renameBlocks.Contains) || blockers.Any(col => Reads(c.Expression, col));

        // Keys, checks and indexes: the removed and changed ones, plus (SQL Server) those on touched columns.
        ModelKey? dropPk = null, addPk = null;
        // Dropped columns of a key that stays (they stay with it) or that is replaced in place (dropped after it).
        var keyColumnsDropped = new List<ModelColumn>();
        if (d.PrimaryKey != null || (t.PrimaryKey != null && Touches(t.PrimaryKey.Columns)))
        {
            dropPk = t.PrimaryKey;
            addPk = s.PrimaryKey;
            // Phase D7: a key the engine cannot change in place (TiDB's clustered keys) stays, with the reason.
            if (_d.KeyChangeRefusal(dropPk, addPk) is { } why)
            {
                _warnings.Add($"{name}: {why}.");
                foreach (var c in dropped.Where(c => t.PrimaryKey?.Columns.Contains(c.Name, _columns) == true).ToList())
                {
                    _warnings.Add($"{name}.{c.Name} is not dropped: it is part of that primary key.");
                    dropped.Remove(c);
                }
                dropPk = addPk = null;
            }
            else if (_d.ReplacesPrimaryKeyInPlace && dropPk != null && addPk != null
                     && keyed.PrimaryKey!.Columns.SequenceEqual(addPk.Columns, _columns))
            {
                // The same columns, retyped or renamed: the key follows them. Its own name cannot change this way.
                if (!_names.Equals(dropPk.Name, addPk.Name)) _warnings.Add($"{name}: the primary key keeps its name {dropPk.Name} (the source's is {addPk.Name}).");
                dropPk = addPk = null;
            }
        }
        (string Sql, string OldKeyNote)? replacePk = addPk != null && _d.ReplacesPrimaryKeyInPlace ? _d.ReplacePrimaryKey(t, addPk) : null;
        if (replacePk != null && dropPk != null)
            // Computed ones first: what they read goes after them.
            foreach (var c in dropped.Where(c => dropPk.Columns.Contains(c.Name, _columns) || KeyReading(c.Name) != null).OrderBy(c => c.Computed == null).ToList())
            {
                keyColumnsDropped.Add(c);
                dropped.Remove(c);
            }
        var uniquesOut = d.Uniques.Removed.Concat(d.Uniques.Changed.Select(x => x.From)).Concat(d.Uniques.Same.Where(x => Touches(x.From.Columns)).Select(x => x.From)).ToList();
        var uniquesIn = d.Uniques.Added.Concat(d.Uniques.Changed.Select(x => x.To)).Concat(d.Uniques.Same.Where(x => Touches(x.From.Columns)).Select(x => x.To)).ToList();
        var checksOut = d.Checks.Removed.Concat(d.Checks.Changed.Select(x => x.From)).Concat(d.Checks.Same.Where(x => CheckTouches(x.From)).Select(x => x.From)).ToList();
        var checksIn = d.Checks.Added.Concat(d.Checks.Changed.Select(x => x.To)).Concat(d.Checks.Same.Where(x => CheckTouches(x.From)).Select(x => x.To)).ToList();
        // A filtered index blocks changes to the columns its WHERE reads, not only to its key and INCLUDE columns.
        bool IndexTouches(ModelIndex i) => Touches(i.Columns.Concat(i.Include ?? [])) || blockers.Any(col => Reads(i.Filter, col));
        var indexesOut = d.Indexes.Removed.Concat(d.Indexes.Changed.Select(x => x.From)).Concat(d.Indexes.Same.Where(x => IndexTouches(x.From)).Select(x => x.From)).ToList();
        var indexesIn = d.Indexes.Added.Concat(d.Indexes.Changed.Select(x => x.To)).Concat(d.Indexes.Same.Where(x => IndexTouches(x.From)).Select(x => x.To)).ToList();
        // Columns dropped for good take their indexes and checks with them; nothing to recreate on them.
        var gone = new HashSet<string>(dropped.Select(c => c.Name), _columns);
        indexesIn.RemoveAll(i => i.Columns.Concat(i.Include ?? []).Any(gone.Contains) || gone.Any(col => Reads(i.Filter, col)));
        checksIn.RemoveAll(c => (c.Columns ?? []).Any(gone.Contains) || gone.Any(col => Reads(c.Expression, col)));
        uniquesIn.RemoveAll(u => u.Columns.Any(gone.Contains));
        plan.KeysChange = dropPk != null || uniquesOut.Count > 0 || indexesOut.Any(i => i.Unique);

        foreach (var i in indexesOut) Step(MigrationPhase.Tables, _d.DropIndex(t, i), $"drop index {i.Name} on {name}");
        foreach (var c in checksOut) Step(MigrationPhase.Tables, _d.DropConstraint(t, c.Name), $"drop check {c.Name} on {name}");
        foreach (var u in uniquesOut) Step(MigrationPhase.Tables, _d.DropConstraint(t, u.Name), $"drop unique key {u.Name} on {name}");
        if (dropPk != null && replacePk == null) Step(MigrationPhase.Tables, _d.DropConstraint(t, dropPk.Name), $"drop primary key {dropPk.Name} on {name}");

        // Defaults: dropped where they change, and (SQL Server) on every column that is altered, replaced or dropped.
        // A renamed column is named by its new name (it is "was" here), so its steps wait for the rename.
        var afterRename = new List<(string? Sql, string Comment)>();
        void StepFor(string column, string? sql, string comment)
        {
            if (renamedTo.Contains(column)) afterRename.Add((sql, comment));
            else Step(MigrationPhase.Tables, sql, comment);
        }
        var defaultsBack = new List<ModelColumn>();
        foreach (var (was, now) in alter.Concat(replace))
        {
            var changes = _d.NormalizeExpression(was.Default ?? "") != _d.NormalizeExpression(now.Default ?? "");
            if (changes || (_d.AlterTypeNeedsDependentsDropped && touched.Contains(was.Name)))
            {
                StepFor(was.Name, _d.DropDefault(t, was), $"drop default of {name}.{was.Name}");
                if (now.Default != null && now.Computed == null) defaultsBack.Add(now);
            }
        }
        if (_d.AlterTypeNeedsDependentsDropped)
            foreach (var c in dropped) Step(MigrationPhase.Tables, _d.DropDefault(t, c), $"drop default of {name}.{c.Name}");

        foreach (var c in dropped) Step(MigrationPhase.Tables, _d.DropColumn(t, c), $"drop column {name}.{c.Name} (data loss)");
        foreach (var (was, _) in replace) StepFor(was.Name, _d.DropColumn(t, was), $"drop column {name}.{was.Name} to recreate it");
        foreach (var (sql, comment) in renameSteps) Step(MigrationPhase.Tables, sql, comment);
        foreach (var (sql, comment) in afterRename) Step(MigrationPhase.Tables, sql, comment);
        foreach (var (was, now) in alter)
            foreach (var sql in _d.AlterColumn(t, was, now)) Step(MigrationPhase.Tables, sql, $"alter column {name}.{now.Name}");
        foreach (var (_, now) in replace) Step(MigrationPhase.Tables, _d.AddColumn(t, now with { Default = null }), $"add column {name}.{now.Name}");
        foreach (var c in added)
        {
            if (!c.Nullable && c.Default == null && c.Identity == null && c.Computed == null)
                _warnings.Add($"{name}.{c.Name} is added as NOT NULL without a default: the script fails if the table has rows.");
            Step(MigrationPhase.Tables, _d.AddColumn(t, c), $"add column {name}.{c.Name}");
        }
        foreach (var c in defaultsBack) Step(MigrationPhase.Tables, _d.AddDefault(t, c), $"set default of {name}.{c.Name}");
        if (d.Options != null) Step(MigrationPhase.Tables, _d.AlterTableOptions(t, s), $"change table options of {name}");

        if (replacePk != null)
        {
            Step(MigrationPhase.Keys, replacePk.Value.Sql, $"make ({string.Join(", ", addPk!.Columns)}) the primary key of {name}");
            foreach (var c in keyColumnsDropped) Step(MigrationPhase.Keys, _d.DropColumn(t, c), $"drop column {name}.{c.Name} (data loss), which the old key held");
            if (dropPk != null && keyColumnsDropped.Count == 0) _warnings.Add($"{name}: {replacePk.Value.OldKeyNote}.");
        }
        else if (addPk != null) Step(MigrationPhase.Keys, _d.AddKey(s, addPk, true), $"add primary key {addPk.Name} on {name}");
        foreach (var u in uniquesIn) Step(MigrationPhase.Keys, _d.AddKey(s, u, false), $"add unique key {u.Name} on {name}");
        foreach (var c in checksIn) Step(MigrationPhase.Keys, _d.AddCheck(s, c), $"add check {c.Name} on {name}");
        foreach (var i in indexesIn) Step(MigrationPhase.Keys, _d.CreateIndex(s, i), $"create index {i.Name} on {name}");
        plan.NewFks.AddRange([.. d.Fks.Added.Select(f => ((ModelFk?)null, f)), .. d.Fks.Changed.Select(x => ((ModelFk?)x.From, x.To))]);
        plan.NewNames = newNames;
        plan.After = t.Columns.Select(c => c.Name).Except(dropped.Concat(keyColumnsDropped).Select(c => c.Name), _columns).Except(renamedFrom, _columns)
            .Concat(renamedTo).Concat(added.Select(c => c.Name)).ToHashSet(_columns);
        return plan;
    }

    // ---------------------------------------------------------------------------------------------- rebuilds (Phase D1)

    /// <summary>Only columns were added (no index, key, check or foreign key change with them).</summary>
    static bool OnlyAddsColumns(TableDiff d) =>
        d.Added.Count > 0 && d.Dropped.Count + d.Altered.Count == 0 && d.PrimaryKey == null && !d.Uniques.Any && !d.Checks.Any && !d.Fks.Any && !d.Indexes.Any;

    /// <summary>Anything but its indexes changed: where ALTER TABLE cannot change it in place (SQLite), the table is rebuilt.</summary>
    static bool NeedsRebuild(TableDiff d) =>
        d.Added.Count + d.Dropped.Count + d.Altered.Count > 0 || d.PrimaryKey != null || d.Uniques.Any || d.Checks.Any || d.Fks.Any || d.DefinitionChanged;

    /// <summary>
    /// SQLite's procedure for any other table change (sqlite.org/lang_altertable.html §7): the source's CREATE TABLE under a
    /// free name, the rows copied for the columns both keep (a confirmed rename copies the old column into the new one),
    /// the old table dropped, the new one renamed. Its indexes are created again after it; its triggers and the views that
    /// read it go before and come back after (they name it, so they count as its dependents). Null when the rebuild would
    /// lose data and data-loss changes are not included: the whole table is left as it is then.
    /// </summary>
    TablePlan? PlanRebuild(ModelTable s, ModelTable t, TableDiff d, List<PossibleRename> renames, bool includeDataLoss, Dictionary<string, HashSet<string>> touchedByTable)
    {
        var name = Name(t.Schema, t.Name);
        var map = new Dictionary<string, string>(_columns); // source column → target column it is copied from
        foreach (var c in s.Columns)
            if (t.Columns.FirstOrDefault(x => _columns.Equals(x.Name, c.Name)) is { } same) map[c.Name] = same.Name;
        foreach (var r in renames)
            if (d.Dropped.Any(c => _columns.Equals(c.Name, r.From)) && d.Added.Any(c => _columns.Equals(c.Name, r.To))) map[r.To] = r.From;
        var copiedFrom = new HashSet<string>(map.Values, _columns);
        var losses = new List<string>();
        foreach (var c in t.Columns.Where(c => c.Computed == null && !copiedFrom.Contains(c.Name))) losses.Add($"drops column {c.Name}");
        foreach (var (was, now) in d.Altered)
        {
            if (SchemaComparer.TypeChanged(was, now)) losses.Add($"changes {now.Name} from {was.Type} to {now.Type}");
            else if (was.Computed == null && now.Computed != null) losses.Add($"makes {now.Name} computed");
        }
        if (losses.Count > 0 && !includeDataLoss)
        {
            _skipped.Add($"rebuild table {name} ({string.Join("; ", losses)})");
            return null;
        }
        foreach (var (was, now) in d.Altered.Where(a => a.From.Nullable && !a.To.Nullable))
            _warnings.Add($"{name}.{now.Name} becomes NOT NULL: the script fails if it holds NULLs.");
        foreach (var c in s.Columns.Where(c => !map.ContainsKey(c.Name) && !c.Nullable && c.Default == null && c.Computed == null && c.Identity == null))
            _warnings.Add($"{name}.{c.Name} is added as NOT NULL without a default: the script fails if the table has rows.");
        // Values go only into stored columns (a computed one computes its own); they may come from a computed one, whose
        // values a rebuild keeps when it becomes stored.
        var copy = s.Columns.Where(c => c.Computed == null && map.ContainsKey(c.Name)).Select(c => (From: map[c.Name], To: c.Name)).ToList();
        var taken = new HashSet<string>(_c.Target.Tables.Concat(_c.Source.Tables).Select(x => x.Name).Concat(_c.Target.Modules.Concat(_c.Source.Modules).Select(m => m.Name)), _names);
        foreach (var ix in _c.Target.Tables.Concat(_c.Source.Tables).SelectMany(x => x.Indexes)) taken.Add(ix.Name);

        var plan = new TablePlan(s, t, d) { After = s.Columns.Select(c => c.Name).ToHashSet(_columns) };
        var steps = _d.RebuildTable(t, s, copy, taken);
        for (var i = 0; i < steps.Count; i++) plan.Steps.Add((MigrationPhase.Tables, steps[i], i == 0 ? $"rebuild table {name}{(losses.Count > 0 ? $" (data loss: {string.Join("; ", losses)})" : "")}" : $"rebuild table {name}, step {i + 1}"));
        foreach (var ix in s.Indexes) plan.Steps.Add((MigrationPhase.Keys, _d.CreateIndex(s, ix), $"create index {ix.Name} on {name} (after the rebuild)"));
        // Every column counts as touched: whatever names the table is dropped before and created again after.
        touchedByTable[TableId(t)] = new HashSet<string>(t.Columns.Select(c => c.Name), _columns);
        _rebuilt.Add(t);
        return plan;
    }

    /// <summary>
    /// The tables whose foreign keys a rebuild or drop can break, as the script leaves them: those rebuilt or created, and
    /// those whose keys reference a rebuilt or dropped table.
    /// </summary>
    List<string> ForeignKeyCheckTables(HashSet<string> droppedTables, HashSet<string> created)
    {
        var changed = new HashSet<string>(_rebuilt.Select(TableId).Concat(droppedTables), _names);
        var check = new List<string>();
        void Add(string name) { if (!check.Contains(name, _names)) check.Add(name); }
        foreach (var t in _rebuilt.Where(t => t.Fks.Length > 0 || _c.Source.Tables.Any(x => _names.Equals(TableId(x), TableId(t)) && x.Fks.Length > 0))) Add(t.Name);
        foreach (var t in _c.Source.Tables.Where(x => created.Contains(TableId(x)) && x.Fks.Length > 0)) Add(t.Name);
        foreach (var t in _c.Target.Tables.Where(x => !droppedTables.Contains(TableId(x))))
            if (t.Fks.Any(f => changed.Contains(TableId(f.RefSchema, f.RefTable)))) Add(t.Name);

        // SQLite refuses to check a foreign key whose parent columns have no unique key ("foreign key mismatch", an error
        // rather than a count): such a table is left out of the check, and the script says which and why.
        ModelTable? Final(string schema, string name)
        {
            var id = TableId(schema, name);
            if (droppedTables.Contains(id)) return null;
            var rebuilt = _rebuilt.Any(r => _names.Equals(TableId(r), id));
            return (created.Contains(id) || rebuilt ? _c.Source.Tables : _c.Target.Tables).FirstOrDefault(x => _names.Equals(TableId(x), id))
                   ?? _c.Target.Tables.FirstOrDefault(x => _names.Equals(TableId(x), id));
        }
        bool UniqueOn(ModelTable p, string[] cols)
        {
            bool Same(string[] keyCols) => keyCols.Length == cols.Length && keyCols.All(k => cols.Contains(k, _columns));
            return (p.PrimaryKey != null && Same(p.PrimaryKey.Columns)) || p.Uniques.Any(u => Same(u.Columns))
                   || p.Indexes.Any(i => i.Unique && i.Filter == null && Same(i.Columns));
        }
        foreach (var name in check.ToList())
        {
            var child = Final("main", name) ?? Final(_c.Target.Tables.FirstOrDefault(x => _names.Equals(x.Name, name))?.Schema ?? "", name);
            if (child == null) continue;
            foreach (var fk in child.Fks)
            {
                if (Final(fk.RefSchema, fk.RefTable) is not { } parent || UniqueOn(parent, fk.RefColumns)) continue;
                _warnings.Add($"Foreign key {fk.Name} on {Name(child.Schema, child.Name)} references {Name(fk.RefSchema, fk.RefTable)}" +
                              $" ({string.Join(", ", fk.RefColumns)}), which has no unique key on those columns: SQLite cannot check it" +
                              $" (\"foreign key mismatch\"), so {Name(child.Schema, child.Name)} is left out of the check before COMMIT, and writes to it fail while foreign keys are on.");
                check.RemoveAll(x => _names.Equals(x, name));
                break;
            }
        }
        return check;
    }

    // ---------------------------------------------------------------------------------------------- module order

    IEnumerable<string> CreateOrder(Dictionary<string, ModelModule> modules) => ModuleOrder.Create(modules, _names, _warnings.Add);
    IEnumerable<string> DropOrder(Dictionary<string, ModelModule> modules) => ModuleOrder.Drop(modules, _names, _warnings.Add);

    // ---------------------------------------------------------------------------------------------- diff view

    /// <summary>One side of an item scripted from its model, so both sides of the diff come from the same generator.</summary>
    public static string? Script(ISchemaCompareDialect d, CompareObjectKind kind, object? obj, int major)
    {
        switch (obj)
        {
            case null: return null;
            case ModelTable t:
                var parts = new List<string> { d.CreateTable(t) };
                parts.AddRange(t.Indexes.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(i => d.CreateIndex(t, i)));
                // Phase D1: where foreign keys live in the CREATE TABLE (SQLite) they are already in it.
                if (!d.RebuildsTables) parts.AddRange(t.Fks.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => d.AddFk(t, f)));
                return string.Join("\n\n", parts) + "\n";
            case ModelModule m: return m.Definition == null ? "-- Encrypted: the definition is not available.\n" : m.Definition.Trim() + "\n";
            case ModelSequence s: return d.CreateSequence(s) + "\n";
            case ModelType ty: return d.CreateType(ty) + "\n";
            case string name: return (kind == CompareObjectKind.Schema ? d.CreateSchema(name) : d.CreateExtension(name)) + "\n";
            default: return null;
        }
    }
}
