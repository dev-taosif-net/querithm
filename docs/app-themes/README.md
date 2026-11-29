# App Themes reference

App Themes shipped in [v0.1.7](../release-notes/v0.1.7.md). The [theme design record](architecture.md) explains the original state, schema and migration decisions. See [architecture ?12](../ARCHITECTURE.md#12-frontend-architecture) for current app behavior.

The original palette data is in [themes.json](themes.json). Run these checkers from the repository root.

~~~sh
node docs/app-themes/check.mjs docs/app-themes/themes.json
node docs/app-themes/check-states.mjs docs/app-themes/themes.json
~~~

## Data file

`themes.json` has this shape:

```
{ "themes": [ { id, name, mode, legacy?, identity, eyeComfort,
                ui: { …30 tokens }, sql: { …16 roles }, fontStyle } ] }
```

- **`ui`:** each key maps to a `--q-*` variable, for example `panel2` → `--q-panel-2` and `info` → `--q-info`. The full
  map is `UI_TOKENS` in architecture.md §2.3.
- **`sql`:** maps to `AppTheme.sql` (architecture.md §2.4):
  - `operator` also fills `wordOperator` and `cast`;
  - `parameter` fills `bind`;
  - `variable` fills `systemVariable`.
