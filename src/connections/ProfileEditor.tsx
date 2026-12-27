// Connection profile editor (§6, §13): engine, auth, TLS, environment, group. The password goes to the
// shell under the chosen retention policy; it is never part of the profile. A pasted connection string is parsed by the
// sidecar's drivers into the same fields and is itself never stored.
//
// One column, read in the same order by the eye, Tab and a screen reader (connection editor redesign, 2026-11-14):
// server type → Connection → Sign in → Profile (environment, name, group) → Advanced. A fixed-size dialog: the header
// and the footer (its status line: test result or what Save is waiting for) stay put and only the body scrolls. A new
// profile preselects neither the server type (the first view offers the engines as tiles) nor the environment; the
// folded Advanced rows show their state in one line and open by themselves on a warning (transportSummary decides).
import { useEffect, useId, useMemo, useRef, useState, type ClipboardEvent, type KeyboardEvent, type ReactNode, type RefObject } from "react";
import { BusyButtonContent } from "../app/LoadingStatus";
import { NumberField } from "../app/controls";
import { SecretInput } from "../app/SecretInput";
import { escapeForDisplay } from "../monitor/format";
import type { AuthKind, Engine, EngineInfo, EnvironmentKind, LocationKind, Profile, SshAuthKind, SshSettings, TlsCertError, TlsMode } from "../ipc/contract";
import { rpc, shell } from "../ipc/client";
import { Modal } from "../app/Modal";
import { readableOnTint, useThemeKey } from "../app/tabStyle";
import { envLabel, sshAccount, useProfiles } from "../store/profiles";
import { useConnections } from "../store/connections";
import { useSettings, type ProdConfirmMode } from "../store/settings";
import { ask, toast } from "../store/ui";
import { isTauri } from "../ipc/transport";
import { confirmDeleteProfile } from "./deleteProfile";
import { PasswordRetention, retentionHint } from "./PasswordRetention";
import { duplicateProfile, endpointKey, isLocal, locationOf, needsSecretFor } from "./auth";
import { cleanGroupName, compareGroupNames, describeGroupChoice, findGroup } from "./groupNames";
import { pickDatabaseFile, requestWriteAccess } from "./fileGrants";
import { loadEngineInfo, offeredEngines, unavailableEngines } from "./engineInfo";
import { EngineLogo } from "./EngineLogo";
import { DatabaseField, type DatabaseChoices } from "./DatabasePicker";
import { DEFAULT_ENGINE, ENGINES as ENGINE_TRAITS, engineTraits, knownEngine } from "../engines";
import { ANY_WARNING, CONSISTENCY_LEVELS, CONSISTENCY_OPTION, DEFAULT_CONSISTENCY } from "../app/consistency";
import { UNCHECKED_CERTIFICATE_NOTE } from "../app/engineNotes";

/** Profile fields only some engines' drivers take. */
interface EngineFields {
  connectionStringExample: string;
  /** Host also takes `host\instance` and `tcp:host`. */
  instanceNames: boolean;
  /** "Trust server certificate"; otherwise a CA certificate file for the verify modes. */
  trustServerCertificate: boolean;
  /** TLS "Default" checks the certificate against a CA file too, so the field shows with it. */
  caWithDefault: boolean;
  multiSubnetFailover: boolean;
  /** Read-only application intent. */
  applicationIntent: boolean;
  /** Host takes one address: a list is refused, where other drivers try its servers in order. */
  oneNode: boolean;
  /** TLS modes that encrypt without checking the server certificate: warned like "Trust server certificate". */
  certNotChecked: TlsMode[];
  /** Words the server-type search also finds the engine by. */
  aliases: string;
}

const FIELDS: Record<Engine, EngineFields> = {
  mssql: {
    connectionStringExample: "Server=localhost,1433;Database=master;User ID=sa;Password=…;Encrypt=True",
    instanceNames: true, trustServerCertificate: true, caWithDefault: false, multiSubnetFailover: true, applicationIntent: true, oneNode: false, certNotChecked: [],
    aliases: "mssql sqlserver sql server azure tsql t-sql",
  },
  pg: {
    connectionStringExample: "Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=…  or  postgres://…",
    instanceNames: false, trustServerCertificate: false, caWithDefault: false, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: [],
    aliases: "postgres postgresql pg psql",
  },
  // A file is only ever picked through the shell's dialog (§13 rule 6): no connection string names one.
  sqlite: {
    connectionStringExample: "",
    instanceNames: false, trustServerCertificate: false, caWithDefault: false, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: [],
    aliases: "sqlite sqlite3 file",
  },
  mySql: {
    connectionStringExample: "Server=localhost;Port=3306;User ID=root;Password=…;Database=…",
    instanceNames: false, trustServerCertificate: false, caWithDefault: true, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: ["require"],
    aliases: "mysql mariadb",
  },
  duckDb: {
    connectionStringExample: "",
    instanceNames: false, trustServerCertificate: false, caWithDefault: false, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: [],
    aliases: "duckdb duck file parquet",
  },
  // Phase D4 (hidden engine). Easy Connect or a descriptor in Data Source; the driver always checks the certificate over
  // TCPS, so no mode encrypts without checking it.
  oracle: {
    connectionStringExample: "Data Source=//localhost:2484/FREEPDB1;User Id=app;Password=…",
    instanceNames: false, trustServerCertificate: false, caWithDefault: true, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: [],
    aliases: "oracle ora plsql pl/sql",
  },
  // Phase D7: MySqlConnector's keywords; TiDB listens on 4000.
  tiDb: {
    connectionStringExample: "Server=localhost;Port=4000;User ID=root;Password=…;Database=…",
    instanceNames: false, trustServerCertificate: false, caWithDefault: true, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: ["require"],
    aliases: "tidb ti db pingcap",
  },
  // Phase D5: the driver's keywords; HTTPS checks the certificate by default, Require skips the check.
  clickHouse: {
    connectionStringExample: "Host=localhost;Port=8443;Protocol=https;Username=default;Password=…;Database=default",
    instanceNames: false, trustServerCertificate: false, caWithDefault: true, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: ["require"],
    aliases: "clickhouse click house olap analytics",
  },
  // Phase D6: libpq keywords and postgresql:// URIs, read by the PostgreSQL rules in the sidecar.
  cockroachDb: {
    connectionStringExample: "Host=localhost;Port=26257;Database=defaultdb;Username=app;Password=…  or  postgresql://…",
    instanceNames: false, trustServerCertificate: false, caWithDefault: false, multiSubnetFailover: false, applicationIntent: false, oneNode: false, certNotChecked: [],
    aliases: "cockroachdb cockroach crdb",
  },
  // Phase D8: the keywords of DataStax's C# driver, read by the sidecar's CassandraConnections.
  cassandra: {
    connectionStringExample: "Contact Points=localhost;Port=9042;Default Keyspace=…;Username=cassandra;Password=…",
    instanceNames: false, trustServerCertificate: false, caWithDefault: true, multiSubnetFailover: false, applicationIntent: false, oneNode: true, certNotChecked: ["require"],
    aliases: "cassandra apache cql",
  },
};

/** Where an engine's databases live: the sidecar's answer when it gave one, else the engine table's. */
function locationsOf(info: readonly EngineInfo[] | null, engine: Engine): LocationKind[] {
  const own = info?.find((i) => i.engine === engine)?.locations;
  return own?.length ? own : ENGINE_TRAITS[engine].locations;
}


/**
 * Sign-ins an engine has that this build cannot use yet, each with the reason (shown under Sign in, never selectable).
 * The sidecar refuses Oracle's too (OracleConnectionStrings.Validate). A profile has no field for Cassandra's: a server that
 * asks for a client certificate is told of when it is opened, and nothing takes an Astra bundle.
 */
export const AUTH_UNAVAILABLE: Record<Engine, { label: string; reason: string }[]> = {
  mssql: [], pg: [], sqlite: [], mySql: [], duckDb: [], tiDb: [], clickHouse: [],
  cockroachDb: [
    { label: "Client certificate", reason: "not available yet: sign in with a user name and password." },
    { label: "Single sign-on (JWT / OIDC)", reason: "not available yet: sign in with a user name and password." },
  ],
  cassandra: [
    { label: "Client certificate", reason: "signing in with a client certificate is not available for Cassandra yet." },
    { label: "Astra secure connect bundle", reason: "Querithm cannot open an Astra secure connect bundle yet." },
  ],
  oracle: [
    { label: "Oracle wallet", reason: "not available yet: give the CA file under Encryption for TCPS, and sign in with a password." },
    { label: "OS authentication (/)", reason: "not available yet: sign in as the database user with its password." },
  ],
};

/** The default port a profile goes to when Port is empty: Oracle's depends on the transport (TCPS 2484, TCP 1521). */
export function defaultPortOf(p: Pick<Profile, "engine" | "tlsMode">): number | null {
  if (knownEngine(p.engine) === "oracle") return p.tlsMode === "disable" ? 1521 : 2484;
  // ClickHouse serves HTTPS and HTTP on different ports.
  if (knownEngine(p.engine) === "clickHouse") return p.tlsMode === "disable" ? 8123 : 8443;
  return engineTraits(p.engine).defaultPort;
}

/** Profile option: the service name is a SID (CONNECT_DATA=(SID=…)) — the sidecar's OracleConnectionStrings.SidOption. */
export const ORACLE_SID_OPTION = "oracleSid";

const AUTH: Record<Engine, { id: AuthKind; label: string }[]> = {
  mssql: [
    { id: "sql", label: "SQL Server login" },
    { id: "windows", label: "Windows integrated" },
    { id: "kerberos", label: "Kerberos (ticket)" },
    { id: "entraInteractive", label: "Microsoft Entra — interactive (browser)" },
    { id: "entraDeviceCode", label: "Microsoft Entra — device code" },
    { id: "entraToken", label: "Microsoft Entra — access token" },
  ],
  pg: [
    { id: "password", label: "Password / SCRAM" },
    { id: "kerberos", label: "Kerberos (GSSAPI)" },
    { id: "entraToken", label: "Entra access token (Azure PostgreSQL)" },
  ],
  sqlite: [{ id: "none", label: "None (a database on this computer)" }],
  mySql: [{ id: "password", label: "Password" }],
  duckDb: [{ id: "none", label: "None (a database on this computer)" }],
  oracle: [{ id: "password", label: "Password" }],
  tiDb: [{ id: "password", label: "Password" }],
  clickHouse: [{ id: "password", label: "Password" }],
  cockroachDb: [{ id: "password", label: "Password / SCRAM" }],
  cassandra: [{ id: "password", label: "Password" }, { id: "none", label: "None (a server that asks for no sign-in)" }],
};

const TLS: Record<Engine, { id: TlsMode; label: string }[]> = {
  mssql: [
    { id: "default", label: "Default — Strict (TDS 8) if supported, else Mandatory" },
    { id: "strict", label: "Strict (SQL Server 2022+)" },
    { id: "mandatory", label: "Mandatory" },
    { id: "optional", label: "Optional (not encrypted) — not recommended" },
  ],
  pg: [
    { id: "default", label: "Require (default)" },
    { id: "verifyFull", label: "Verify full (CA + host name)" },
    { id: "verifyCa", label: "Verify CA" },
    { id: "prefer", label: "Prefer (falls back to plain text)" },
    { id: "disable", label: "Disable — not recommended" },
  ],
  sqlite: [],
  duckDb: [],
  // The PostgreSQL transport's modes (Npgsql SSL Mode); a secure cluster refuses connections without TLS.
  cockroachDb: [
    { id: "default", label: "Require (default)" },
    { id: "verifyFull", label: "Verify full (cluster CA + host name)" },
    { id: "verifyCa", label: "Verify CA" },
    { id: "disable", label: "Disable — insecure clusters only, not recommended" },
  ],
  // The sidecar's OracleConnectionStrings.TransportFor: TCPS always checks the chain; Oracle has no opportunistic TLS.
  oracle: [
    { id: "default", label: "TCPS — Verify full (certificate and server name, default)" },
    { id: "verifyCa", label: "TCPS — Verify CA (certificate chain; server name not checked)" },
    { id: "disable", label: "TCP — not encrypted (not recommended)" },
  ],
  // The sidecar's ClickHouseConnections: HTTPS and HTTP are separate ports, so there is no "prefer TLS".
  clickHouse: [
    { id: "default", label: "HTTPS — Verify full (certificate and host name, default)" },
    { id: "verifyCa", label: "HTTPS — Verify CA (certificate chain; host name not checked)" },
    { id: "require", label: "HTTPS — Require (encrypted, certificate not checked) — not recommended" },
    { id: "disable", label: "HTTP — not encrypted (not recommended)" },
  ],
  // The sidecar's CassandraConnections: a port speaks TLS or it does not, so there is no "prefer TLS".
  cassandra: [
    { id: "default", label: "Default — Verify full (certificate and host name)" },
    { id: "verifyCa", label: "Verify CA (certificate chain; host name not checked)" },
    { id: "require", label: "Require (encrypted, certificate not checked) — not recommended" },
    { id: "disable", label: "Disable — not recommended" },
  ],
  mySql: [
    { id: "default", label: "Default — Verify full (certificate and host name)" },
    { id: "verifyCa", label: "Verify CA" },
    { id: "require", label: "Require (encrypted, certificate not checked) — not recommended" },
    { id: "prefer", label: "Prefer (falls back to plain text)" },
    { id: "disable", label: "Disable — not recommended" },
  ],
  // Phase D7: MySqlConnector's modes, as for MySQL.
  tiDb: [
    { id: "default", label: "Default — Verify full (certificate and host name)" },
    { id: "verifyCa", label: "Verify CA" },
    { id: "require", label: "Require (encrypted, certificate not checked) — not recommended" },
    { id: "prefer", label: "Prefer (falls back to plain text)" },
    { id: "disable", label: "Disable — not recommended" },
  ],
};

// A new server profile's Host starts empty: "localhost" is only its placeholder, and an empty host goes out as none
// (withDefaultHost), which every server engine's sidecar provider reads as localhost.
const empty = (engine: Engine): Profile => {
  const server = ENGINE_TRAITS[engine].locations.includes("server");
  return {
    id: "", name: "", engine, host: server ? "" : null, port: null, auth: ENGINE_TRAITS[engine].defaultAuth, username: ENGINE_TRAITS[engine].defaultUser,
    databaseDefault: ENGINE_TRAITS[engine].defaultDatabase, environment: "dev", color: null, groupName: null, tlsMode: "default", trustCert: false, caPath: null,
    timeoutS: 15, commandTimeoutS: 0, options: null, passwordRetention: "once", createdAt: 0, updatedAt: 0,
    ...(server ? {} : { location: ENGINE_TRAITS[engine].locations[0], file: null }),
  };
};

/** The fields the editor checks itself and shows a message at (L25); the sidecar names the same ones when it refuses. */
export type FieldKey = "name" | "host" | "port" | "service" | "file" | "groupName";
const FIELD_ORDER: FieldKey[] = ["name", "host", "port", "service", "file", "groupName"];
/** What Test checks (a name is needed only to save). */
const CONNECT_FIELDS: FieldKey[] = ["host", "port", "service", "file"];
/** As the sidecar's ProfileRules.MaxHostLength. */
const MAX_HOST = 1024;

/**
 * What is wrong with each field, as the sidecar's ProfileRules would refuse it: a name, a host of at most 1024
 * characters without control characters, and a port of 1–65535 for a server, a picked file for a database file. An
 * empty host or port is the engine's default (W9: the sidecar takes no host as localhost for SQL Server, PostgreSQL
 * and MySQL / MariaDB), so neither is required; `withDefaultHost` sends an empty host as none.
 */
export function profileFieldErrors(p: Profile): Partial<Record<FieldKey, string>> {
  const e: Partial<Record<FieldKey, string>> = {};
  if (!p.name.trim()) e.name = "Give the profile a name.";
  // The sidecar's group rule (PT8-3), said at the field before Save sends it.
  const group = cleanGroupName(p.groupName);
  if (group.error) e.groupName = group.error;
  if (isLocal(p)) {
    if (locationOf(p) === "file" && !p.file) e.file = "Pick the database file first.";
    return e;
  }
  const host = p.host ?? "";
  // eslint-disable-next-line no-control-regex
  if (host.length > MAX_HOST || /[\u0000-\u001f\u007f-\u009f]/.test(host)) e.host = `The host must be at most ${MAX_HOST} characters, without line breaks or control characters.`;
  // As the sidecar's CassandraConnections.Validate.
  else if (FIELDS[knownEngine(p.engine)].oneNode && /[,;\s]/.test(host.trim())) e.host = "Querithm connects to one node. Enter one address.";
  if (p.port != null && !(Number.isInteger(p.port) && p.port >= 1 && p.port <= 65535)) {
    const dflt = defaultPortOf(p);
    e.port = `Enter a port from 1 to 65535${dflt == null ? "" : `, or leave it empty for ${dflt}`}.`;
  }
  // Oracle: the service (or SID) is the connection target, as the sidecar's OracleConnectionStrings.ValidService reads it.
  if (knownEngine(p.engine) === "oracle") {
    const service = (p.databaseDefault ?? "").trim();
    const sid = p.options?.[ORACLE_SID_OPTION] === "true";
    if (!service) e.service = sid ? "Enter the SID." : "Enter the service name (for example FREEPDB1 or ORCLPDB1).";
    else if (service.length > 128 || !/^[A-Za-z0-9_.$#-]+$/.test(service)) e.service = `The ${sid ? "SID" : "service name"} may hold letters, digits and _ . $ # - only.`;
  }
  return e;
}

/**
 * A server profile whose host field is blank goes out with no host: the sidecar then uses the engine's default
 * (localhost), where an empty text would reach the driver as an empty server name. File engines have no host.
 */
export function withDefaultHost(p: Profile): Profile {
  return !isLocal(p) && p.host != null && !p.host.trim() ? { ...p, host: null } : p;
}

/**
 * The Encryption row's one-line state, and the only place that decides it: the folded row, its warning colour, the
 * auto-open and the Production acknowledgement all read this. `risk` is "plain" when the connection may run
 * unencrypted, "unchecked" when it encrypts without checking the server certificate; PostgreSQL's default Require is
 * named as it is but not flagged, as before (§13.2).
 */
/** Fields that name or file a profile without changing how its connection is built. */
const IDENTITY_FIELDS = new Set(["name", "groupName", "createdAt", "updatedAt"]);

/** Only the name or group differ: the connection is built the same, so an open one needs no reconnect. */
export function identityOnlyChange(a: Profile, b: Profile): boolean {
  const x = a as unknown as Record<string, unknown>;
  const y = b as unknown as Record<string, unknown>;
  for (const k of new Set([...Object.keys(x), ...Object.keys(y)]))
    if (!IDENTITY_FIELDS.has(k) && JSON.stringify(x[k] ?? null) !== JSON.stringify(y[k] ?? null)) return false;
  return true;
}

export function transportSummary(p: Pick<Profile, "engine" | "tlsMode" | "trustCert" | "location">): { text: string; tone: "ok" | "warn" | "muted"; risk: "plain" | "unchecked" | null } {
  if (isLocal(p)) return { text: "Not used for a database on this computer", tone: "muted", risk: null };
  const f = FIELDS[knownEngine(p.engine)];
  const m = p.tlsMode;
  if (m === "optional" || m === "disable") return { text: "Not encrypted", tone: "warn", risk: "plain" };
  if (m === "prefer") return { text: "May fall back to plain text", tone: "warn", risk: "plain" };
  // SqlClient checks the certificate under Strict whatever TrustServerCertificate says.
  if ((f.trustServerCertificate && p.trustCert && m !== "strict") || f.certNotChecked.includes(m)) return { text: "Encrypted · certificate not checked", tone: "warn", risk: "unchecked" };
  // PostgreSQL's default (Require) encrypts without checking the certificate, as MySQL's Require does: not a warning on
  // its own (it is the engine's default, §13.2), but a Production profile is asked about it like the others.
  if ((knownEngine(p.engine) === "pg" || knownEngine(p.engine) === "cockroachDb") && (m === "default" || m === "require")) return { text: "Encrypted (Require) · certificate not checked", tone: "muted", risk: "unchecked" };
  return { text: "Encrypted · certificate checked", tone: "ok", risk: null };
}

/**
 * Whether the Database field offers the server's databases, as the editor shows that field: a server engine whose
 * connection may open any of them. Oracle's field is a service name (one per connection) and a file engine has none;
 * the sidecar refuses the list for those with the reason too (TestDatabaseList).
 */
export function hasDatabaseList(p: Profile): boolean {
  return !isLocal(p) && knownEngine(p.engine) !== "oracle";
}

/** A box the user types into (not a checkbox, radio or button). */
const NOT_TYPED = new Set(["checkbox", "radio", "button", "submit", "reset", "range", "color", "file"]);
function isTextField(el: EventTarget | null): boolean {
  return el instanceof HTMLTextAreaElement || (el instanceof HTMLInputElement && !NOT_TYPED.has(el.type));
}

/** The name offered until the user types one: host / database for a server, the file's name for a file. */
export function suggestedName(p: Profile): string {
  if (isLocal(p)) return locationOf(p) === "file" ? (p.file?.displayName ?? "") : `${engineTraits(p.engine).shortLabel} (in-memory)`;
  const host = (p.host ?? "").trim() || "localhost";
  const db = (p.databaseDefault ?? "").trim();
  return db ? `${host} / ${db}` : host;
}

/**
 * A host or database name with a word that usually means Production ("db-prod-01", "billing.prd"). It only ever
 * offers Prod, never chooses an environment: a tunnelled or port-forwarded Prod server shows up as localhost, so no
 * name may ever suggest a lower environment.
 */
export function looksLikeProduction(...names: (string | null | undefined)[]): string | null {
  for (const n of names) {
    const word = (n ?? "").toLowerCase().split(/[^a-z0-9]+/).find((w) => /^(prod|prd|live|production)\d*$/.test(w));
    if (word) return word;
  }
  return null;
}

/**
 * SQL Server hosts that almost always serve SQL Server's built-in self-signed certificate (IP addresses, localhost,
 * named instances, single-label intranet hostnames): offered a clear Trust server certificate hint before Save.
 */
export function looksLikeSelfSignedMssqlHost(host: string | null | undefined, opts?: { includeSingleLabel?: boolean }): boolean {
  let h = (host ?? "").trim();
  if (!h) return false;
  h = h.replace(/^(tcp|np|lpc):/i, "").trim();
  if (!h) return false;
  if (h.includes("\\")) return true; // host\instance, .\SQLEXPRESS, (localdb)\...
  const comma = h.lastIndexOf(",");
  if (comma > 0 && /^\d+$/.test(h.slice(comma + 1).trim())) h = h.slice(0, comma).trim();
  const low = h.toLowerCase();
  if (!low) return false;
  if (low === "localhost" || low === "." || low === "(local)") return true;
  if (/^\d{1,3}(\.\d{1,3}){3}$/.test(low)) return true; // IPv4
  if (/^\[?[0-9a-f:]+\]?$/i.test(low) && (low.match(/:/g)?.length ?? 0) >= 2) return true; // IPv6 (not host:port)
  return (opts?.includeSingleLabel ?? true) && !low.includes("."); // single-label internal hostname (public CAs cannot sign these)
}

/** Text pasted into Host that is really a connection string or a URI: offered to the parser instead. */
export function looksLikeConnectionString(text: string): boolean {
  const t = text.trim();
  return /^[a-z][a-z0-9+.-]*:\/\//i.test(t) || (t.includes("=") && t.includes(";"));
}

/** "db01:5433" typed in Host, split into host and port; null for SQL Server (`host,port`, `host\instance`) and IPv6. */
export function splitHostPort(host: string, engine: Engine): { host: string; port: number } | null {
  if (engine === "mssql") return null;
  const m = /^([^:\s]+):(\d{1,5})$/.exec(host.trim());
  return m ? { host: m[1], port: Number(m[2]) } : null;
}

export { endpointKey } from "./auth";

/** A server's version as the success line shows it: its first words only, so a server cannot write its own claims there. */
export function shownVersion(v: string | null | undefined): string {
  const head = (v ?? "").split(/[\r\n(,;]/)[0].trim().slice(0, 80);
  return escapeForDisplay(head) || "unknown version";
}

/** Which kind of secret a sign-in keeps: a password, or an access token. */
function secretKind(a: AuthKind): "token" | "password" {
  return a === "entraToken" ? "token" : "password";
}

/**
 * What a test result belongs to: everything that reaches the server, normalised as Test sends it (not the name or
 * environment), and whether a saved secret is marked Forget (Test then runs without it, as the saved profile will).
 */
function testKey(p: Profile, secret: string, sshSecret: string, forgot: readonly [boolean, boolean]): string {
  return JSON.stringify([{ ...withDefaultHost(p), username: p.auth === "none" ? null : p.username, name: "", groupName: null, environment: null, color: null, passwordRetention: null, passwordRetentionMinutes: null }, secret, sshSecret, forgot]);
}

/**
 * A profile as text for "did anything change": keys in one order, and a field set to null the same as one left out
 * (the sidecar leaves nulls out of the profiles it sends; the editor's fields write them).
 */
function profileText(p: Profile): string {
  return JSON.stringify(p, (_key, v: unknown) =>
    v && typeof v === "object" && !Array.isArray(v)
      ? Object.fromEntries(Object.entries(v as Record<string, unknown>).filter(([, x]) => x != null).sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0)))
      : v);
}

/** What Test and Save act on: the fields, or the fields after merging the connection string. */
type Draft = { p: Profile; secret: string; touched: boolean };
/** Problems found on Save that live outside profileFieldErrors (UI-only choices). */
type Focusable = FieldKey | "environment" | "ack" | "ca" | "sshHost" | "sshUser";

export function ProfileEditor({ profileId, preset, copyOf, openEncryption, onClose, onSaved, onConnect }: {
  profileId?: string; preset?: Engine; copyOf?: string; openEncryption?: boolean; onClose: () => void;
  /** After a successful save, once the editor has closed (the Connect dialog comes back with the profile active). */
  onSaved?: (saved: Profile) => void;
  /** After Save & Connect succeeds, once the editor has closed (connects the saved profile immediately). */
  onConnect?: (saved: Profile) => void;
}) {
  const existing = useProfiles((s) => s.profiles.find((p) => p.id === profileId));
  const groups = useProfiles((s) => s.groups);
  const allProfiles = useProfiles((s) => s.profiles);
  const [start] = useState(() => {
    if (existing) return { p: existing, known: true };
    const source = copyOf ? useProfiles.getState().byId(copyOf) : undefined;
    return source ? { p: duplicateProfile(source), known: true, fromEnv: source.environment } : { p: empty(preset ?? DEFAULT_ENGINE), known: false };
  });
  const [p, setP] = useState<Profile>(start.p);
  // The fields as they are now, for an answer that arrives after the user went on typing (the Database list).
  const pRef = useRef(p);
  pRef.current = p;
  // Every edit the user makes while the editor is open (any input event, the secret fields and drafts included): a
  // Database list that arrives after one does not open over the user's typing.
  const editsRef = useRef(0);
  useEffect(() => {
    const count = (e: Event) => {
      if (isTextField(e.target)) editsRef.current++; // ticking a box or choosing an option is not typing
    };
    document.addEventListener("input", count, true);
    return () => document.removeEventListener("input", count, true);
  }, []);
  // A new profile names neither its server type nor its environment until the user picks them (a preset names the type).
  const [engineChosen, setEngineChosen] = useState(start.known || !!preset);
  const [animated, setAnimated] = useState(false);
  const [envChosen, setEnvChosen] = useState(start.known);
  const [nameTouched, setNameTouched] = useState(start.known);
  // G1: an untouched Group field follows the live profile at Save, so a rename made while the editor was open is kept.
  const [groupTouched, setGroupTouched] = useState(false);
  // The engines this sidecar exposes; null until it answers (or when it cannot), which offers the fallback engines.
  const [engineInfo, setEngineInfo] = useState<EngineInfo[] | null>(null);
  useEffect(() => {
    let live = true;
    void loadEngineInfo().then((list) => live && list && setEngineInfo(list));
    return () => {
      live = false;
    };
  }, []);
  // Whether the keyring holds this profile's secret; null until the shell answers (shown as saved, as before).
  const [savedSecret, setSavedSecret] = useState<boolean | null>(null);
  useEffect(() => {
    if (!existing) return;
    let live = true;
    Promise.resolve(shell.secretExists?.(existing.id)).then((v) => live && typeof v === "boolean" && setSavedSecret(v), () => {});
    return () => {
      live = false;
    };
  }, [existing?.id]);
  // The same for the tunnel's password or passphrase ("<id>:ssh"): a key file without a passphrase has none.
  const [sshSaved, setSshSaved] = useState<boolean | null>(null);
  useEffect(() => {
    if (!existing?.ssh) return;
    let live = true;
    Promise.resolve(shell.secretExists?.(sshAccount(existing.id))).then((v) => live && typeof v === "boolean" && setSshSaved(v), () => {});
    return () => {
      live = false;
    };
  }, [existing?.id]); // eslint-disable-line react-hooks/exhaustive-deps
  // A picked file's access as the shell last reported it (a new grant starts read-only).
  const [access, setAccess] = useState<"readOnly" | "readWrite" | null>(null);
  const [secret, setSecret] = useState("");
  const [secretTouched, setSecretTouched] = useState(false);
  const [changeSecret, setChangeSecret] = useState(false);
  // Forget runs on Save, so Cancel keeps the secret.
  const [forget, setForget] = useState(false);
  // SSH tunnel: its password or key passphrase is a keyring entry of its own.
  const [sshSecret, setSshSecret] = useState("");
  const [sshSecretTouched, setSshSecretTouched] = useState(false);
  const [sshForget, setSshForget] = useState(false);
  const [test, setTest] = useState<{ ok: boolean; text: string; key: string } | null>(null);
  // The Database field's list from the last Test, kept with the endpoint it was read from (endpointKey: server, sign-in,
  // encryption, tunnel), so it is offered only while the fields still point there; the database itself may change.
  const [dbChoices, setDbChoices] = useState<(DatabaseChoices & { key: string }) | null>(null);
  const [dbOpen, setDbOpen] = useState(false);
  const [busyAction, setBusyAction] = useState<"parse" | "test" | "save" | "saveConnect" | null>(null);
  const busyRef = useRef(false);
  const mountedRef = useRef(true);
  useEffect(() => {
    mountedRef.current = true;
    return () => { mountedRef.current = false; };
  }, []);
  const busy = busyAction != null;
  const beginBusy = (action: "parse" | "test" | "save" | "saveConnect") => {
    if (busyRef.current) return false;
    busyRef.current = true;
    setBusyAction(action);
    return true;
  };
  const endBusy = () => {
    busyRef.current = false;
    setBusyAction(null);
  };
  const [certOffer, setCertOffer] = useState<{ cert: TlsCertError; key: string; fromSaveConnect: boolean } | null>(null);
  const [saveConnectFailedKey, setSaveConnectFailedKey] = useState<string | null>(null);
  const [selfSignedDismissed, setSelfSignedDismissed] = useState<string | null>(null);
  const [hostBlurred, setHostBlurred] = useState(start.known);
  const [showSecret, setShowSecret] = useState(false);
  const [pasteOpen, setPasteOpen] = useState(false);
  const [pastedIntoHost, setPastedIntoHost] = useState(false);
  const [connStr, setConnStr] = useState("");
  const [parsed, setParsed] = useState<{ engine: Engine; unknown: string[]; notApplied: string[]; notes: string[] } | null>(null);
  const [undo, setUndo] = useState<{ before: Profile; access: "readOnly" | "readWrite" | null; text: string } | null>(null);
  const [note, setNote] = useState<string | null>(null);
  const [portOffer, setPortOffer] = useState<Engine | null>(null);
  const [prodDismissed, setProdDismissed] = useState<string | null>(null);
  const [lowerProd, setLowerProd] = useState<EnvironmentKind | null>(null);
  // Keyed by engine|env|tlsMode|trustCert so any transport/env change resets it automatically, and an explicit TLS
  // recovery action ("Trust on Production & connect") satisfies it in one step without stopping the user a second time.
  const [ackFor, setAckFor] = useState<string | null>(null);
  const [confirmDiscard, setConfirmDiscard] = useState(false);
  const keepRef = useRef<HTMLButtonElement>(null);
  // The question takes focus, so Enter keeps editing and nothing behind it reacts.
  useEffect(() => {
    if (confirmDiscard) keepRef.current?.focus();
  }, [confirmDiscard]);
  const [showSummary, setShowSummary] = useState(false);
  // Field messages (L25): shown once Save or Test was tried (the port also on leaving it); the sidecar's refusal of a
  // field shows there until the profile changes.
  const [shown, setShown] = useState<ReadonlySet<FieldKey>>(new Set());
  const [refused, setRefused] = useState<{ field: FieldKey; message: string } | null>(null);
  const [focusField, setFocusField] = useState<Focusable | null>(null);
  const [initial] = useState(() => profileText(start.p));
  const fid = useId();
  const refs = {
    name: useRef<HTMLInputElement>(null), host: useRef<HTMLInputElement>(null), port: useRef<HTMLInputElement>(null), file: useRef<HTMLButtonElement>(null),
    service: useRef<HTMLInputElement>(null), groupName: useRef<HTMLInputElement>(null),
    engine: useRef<HTMLButtonElement>(null), environment: useRef<HTMLButtonElement>(null), ack: useRef<HTMLInputElement>(null), ca: useRef<HTMLInputElement>(null),
    sshHost: useRef<HTMLInputElement>(null), sshUser: useRef<HTMLInputElement>(null),
  };
  const set = (patch: Partial<Profile>) => {
    setP((x) => ({ ...x, ...patch }));
    setRefused(null);
    setCertOffer(null);
    setSaveConnectFailedKey(null);
  };
  const needsSecret = needsSecretFor(p.auth);
  // A saved password is not a token (or the reverse): after switching between them the saved secret is not reused.
  const kindChanged = !!existing && needsSecretFor(existing.auth) && needsSecret && secretKind(existing.auth) !== secretKind(p.auth);
  const sshKindChanged = !!existing?.ssh && !!p.ssh && existing.ssh.auth !== p.ssh.auth;
  // A saved secret is sent only to the server it was saved for: after the server, sign-in, encryption or tunnel changes,
  // the shell must not fill it in (it would reach whatever the edited profile names), so it is typed again or asked for
  // when connecting, and Save removes the old one.
  const endpointChanged = !!existing && endpointKey(existing) !== endpointKey(p);
  // A file or memory database: no server, sign-in, TLS or SSH fields (Phase D0a); environment and Prod guards stay.
  const local = isLocal(p);
  const traits = engineTraits(p.engine);
  const fields = FIELDS[knownEngine(p.engine)];
  const defaultPort = defaultPortOf(p);
  const oracle = knownEngine(p.engine) === "oracle";
  const consistency = p.options?.[CONSISTENCY_OPTION] || DEFAULT_CONSISTENCY;
  const oracleSid = oracle && p.options?.[ORACLE_SID_OPTION] === "true";
  const offered = offeredEngines(engineInfo, existing?.engine);
  const unavailable = unavailableEngines(engineInfo);
  // Until the user types a name the suggestion is the name; an emptied name falls back to it (its placeholder).
  const withName = (x: Profile): Profile => ({ ...x, name: nameTouched && x.name.trim() ? x.name : suggestedName(x) });
  const name = nameTouched ? p.name : suggestedName(p);
  const errors = profileFieldErrors(withName(p));
  // A file profile without its file has no name yet either: that is said once, at the file.
  const fieldError = (f: FieldKey) => (shown.has(f) && !(f === "name" && errors.file) ? errors[f] : undefined) ?? (refused?.field === f ? refused.message : undefined);
  const errId = (f: string) => `${fid}-${f}-error`;
  /** The field's error (aria-invalid and aria-describedby point at it), plus any hint ids it also has. */
  const invalidProps = (f: FieldKey, ...hints: (string | undefined)[]) => {
    const e = fieldError(f);
    const describedBy = [...hints, e ? errId(f) : undefined].filter(Boolean).join(" ");
    return { "aria-invalid": e ? true : undefined, "aria-describedby": describedBy || undefined };
  };
  const errorLine = (f: FieldKey, className = "") => {
    const e = fieldError(f);
    return e ? <span id={errId(f)} className={`flex items-start gap-1.5 mt-1.5 text-[11px] text-err ${className}`}><span className="mt-px shrink-0"><Icon d={ICON.circleAlert} size={12} /></span>{e}</span> : null;
  };

  const transport = transportSummary(p);
  const transportAckKey = (draft: Profile) => `${draft.engine}|${draft.environment}|${draft.tlsMode}|${!!draft.trustCert}`;
  // On Production a weak transport needs an explicit confirmation once; a profile that was already saved so is
  // not asked again until its environment or transport changes.
  const needsTransportAck = (draft: Profile) => envChosen && draft.environment === "prod" && !!transportSummary(draft).risk
    && (!existing || existing.environment !== "prod" || existing.engine !== draft.engine || existing.tlsMode !== draft.tlsMode || existing.trustCert !== draft.trustCert);
  const ack = ackFor === transportAckKey(p);
  const ackNeeded = needsTransportAck(p) && !ack;
  const [open, setOpen] = useState(() => ({
    enc: !local && (!!openEncryption || transport.tone === "warn" || p.tlsMode !== "default" || p.trustCert || !!p.caPath),
    ssh: !!p.ssh,
    time: (p.timeoutS ?? 15) !== 15 || (p.commandTimeoutS ?? 0) !== 0,
    avail: p.options?.multiSubnetFailover === "true" || p.options?.applicationIntent === "readOnly",
    level: !!p.options?.[CONSISTENCY_OPTION],
  }));
  // A row never folds a warning away: it opens when its state becomes risky.
  useEffect(() => {
    if (transport.tone === "warn" || ackNeeded) setOpen((o) => (o.enc ? o : { ...o, enc: true }));
  }, [transport.tone, ackNeeded]);

  // What a test result belongs to: a later change to anything that reaches the server marks it out of date.
  const connKey = testKey(p, secret, sshSecret, [forget, sshForget]);
  const testStale = !!test && test.key !== connKey;
  // The Database field's list belongs to the server it was read from; the tip shows until the user has a name or a list.
  const dbList = dbChoices && dbChoices.key === endpointKey(p) ? dbChoices : null;
  const noun = engineTraits(p.engine).databaseNoun;
  const dbHint = !hasDatabaseList(p)
    ? null
    : dbList
      ? (dbList.items.length
        ? (dbOpen ? null : `${dbList.items.length} ${noun}${dbList.items.length === 1 ? "" : "s"} found. Click the field to choose one, or type a name.`)
        : dbList.note ?? `The server listed no ${noun}s you can open. Type the name instead.`)
      : ownDatabase(p) ? null : `Not sure of the name? Test connection lists this server's ${noun}s.`;
  // A list that no longer applies (another server) never opens by itself when the fields come back to it.
  useEffect(() => {
    if (dbOpen && !dbList) setDbOpen(false);
  }, [dbOpen, dbList]);
  const dirty = profileText(p) !== initial || !!secret || !!sshSecret || forget || sshForget || !!connStr || (!start.known && (engineChosen !== !!preset || envChosen));

  /** A tunnel needs its bastion and user (the sidecar would refuse an empty one with a driver message). */
  const sshProblems = (d: Profile): { key: Focusable; text: string }[] => {
    if (isLocal(d) || !d.ssh) return [];
    const list: { key: Focusable; text: string }[] = [];
    if (!d.ssh.host.trim()) list.push({ key: "sshHost", text: "Enter the SSH bastion host." });
    if (!d.ssh.username.trim()) list.push({ key: "sshUser", text: "Enter the SSH user name." });
    return list;
  };

  /** Every problem Save would stop at, in reading order. */
  const problems = (d: Profile, ackOverride: string | null = ackFor): { key: Focusable; text: string }[] => {
    const list: { key: Focusable; text: string }[] = [];
    const errs = profileFieldErrors(d);
    for (const f of ["host", "port", "service", "file"] as FieldKey[]) if (errs[f]) list.push({ key: f, text: errs[f]! });
    if (!envChosen) list.push({ key: "environment", text: "Choose the environment: Local, Dev, Test, Staging or Prod." });
    // A missing file is the reason there is no name yet: it is said once, at the file.
    if (errs.name && !errs.file) list.push({ key: "name", text: errs.name });
    if (errs.groupName) list.push({ key: "groupName", text: errs.groupName });
    list.push(...sshProblems(d));
    // A pending connection string may have changed the transport since this render. An earlier acknowledgement
    // belongs only to the transport key it confirmed, never to newly parsed settings.
    if (needsTransportAck(d) && ackOverride !== transportAckKey(d)) list.push({ key: "ack", text: `Confirm that this Production connection is ${transportSummary(d).risk === "plain" ? "not encrypted" : "not checking the certificate"}.` });
    return list;
  };
  const summary = showSummary ? problems(withName(p)) : [];

  useEffect(() => {
    if (!focusField) return;
    refs[focusField].current?.focus();
    setFocusField(null);
  }, [focusField]); // eslint-disable-line react-hooks/exhaustive-deps

  /** Shows these fields' messages and focuses the first one that has a message (opening its row if folded). */
  const reveal = (fieldsToShow: FieldKey[], bad: Focusable[]) => {
    setShown((cur) => new Set([...cur, ...fieldsToShow]));
    const order: Focusable[] = ["host", "port", "service", "file", "environment", "name", "groupName", "sshHost", "sshUser", "ack"];
    const first = order.find((f) => bad.includes(f));
    if (!first) return;
    if (first === "ack") setOpen((o) => ({ ...o, enc: true }));
    if (first === "sshHost" || first === "sshUser") setOpen((o) => ({ ...o, ssh: true }));
    setFocusField(first);
  };

  // Settings the string names replace the fields; the rest keep their values. The type it names is the server type.
  const parse = async (text = connStr): Promise<Draft | null> => {
    if (!text.trim()) {
      setTest({ ok: false, text: "Paste a connection string first.", key: connKey });
      return null;
    }
    try {
      const r = await rpc("profile.parseConnectionString", { profile: p, connectionString: text });
      const d: Draft = { p: { ...r.profile, name: nameTouched ? p.name : "" }, secret: r.secret ?? secret, touched: r.secret != null || secretTouched };
      setP(d.p);
      setSecret(d.secret);
      setSecretTouched(d.touched);
      if (r.secret != null) setChangeSecret(true);
      setAnimated(true);
      setEngineChosen(true);
      setUndo(null);
      setParsed({ engine: r.profile.engine, unknown: r.unknown, notApplied: r.notApplied, notes: r.notes ?? [] });
      setConnStr("");
      setPasteOpen(false);
      setPastedIntoHost(false);
      return d;
    } catch (e) {
      setParsed(null);
      setTest({ ok: false, text: (e as Error).message || "Failed", key: connKey });
      return null;
    }
  };

  // Text still in the paste box is read first, so Test and Save never ignore it.
  const draft = async (): Promise<Draft | null> => {
    const d = connStr.trim() ? await parse() : { p, secret, touched: secretTouched };
    return d && { ...d, p: withDefaultHost(withName(d.p)) };
  };

  const fillFromString = async (text = connStr) => {
    if (!beginBusy("parse")) return;
    setTest(null);
    try {
      await parse(text);
      setHostBlurred(true);
    } finally {
      endBusy();
    }
  };

  const probe = async (d: Draft, listDatabases = false): Promise<{ ok: boolean; text: string; key: string; cert?: TlsCertError; listed?: DatabaseChoices }> => {
    const endpointChanged = !!existing && endpointKey(existing) !== endpointKey(d.p);
    const kindChanged = !!existing && needsSecretFor(existing.auth) && needsSecretFor(d.p.auth) && secretKind(existing.auth) !== secretKind(d.p.auth);
    const sshKindChanged = !!existing?.ssh && !!d.p.ssh && existing.ssh.auth !== d.p.ssh.auth;
    // A saved secret is used unless one was typed, the saved one is of another kind, or it is marked Forget (Save
    // deletes it, so Test runs without it, as a new profile with nothing typed does).
    const typed = (d.touched && !!d.secret) || !existing || kindChanged || endpointChanged || forget;
    const sshTyped = (sshSecretTouched && !!sshSecret) || !existing || sshKindChanged || endpointChanged || sshForget;
    const key = testKey(d.p, d.secret, sshSecret, [forget, sshForget]);
    for (let round = 0; round < 2; round++) {
      const r = await rpc("profile.test", {
        profileId: typed && sshTyped ? null : existing!.id, profile: d.p, secret: typed ? d.secret : null, sshSecret: sshTyped ? (sshSecret || (sshForget || sshKindChanged || endpointChanged ? "" : null)) : null,
        listDatabases,
      });
      // An untrusted bastion key is shown to the user, never accepted automatically.
      if (!r.ok && r.untrustedHostKey && round === 0) {
        const hostKey = r.untrustedHostKey;
        if (await ask<boolean>((resolve) => ({ kind: "hostKey", hostKey, resolve }))) {
          await rpc("ssh.trustHostKey", hostKey);
          continue;
        }
      }
      const notes = r.notes.length ? ` — ${r.notes.join(" ")}` : "";
      const items = Array.isArray(r.databases) ? r.databases.filter((x) => typeof x?.name === "string" && x.name.length > 0) : null;
      if (r.ok) {
        const listed = listDatabases && (items || r.databasesNote) ? { items: items ?? [], note: r.databasesNote ?? null } : undefined;
        const found = items?.length ? ` · ${items.length} ${engineTraits(d.p.engine).databaseNoun}${items.length === 1 ? "" : "s"}` : "";
        return { ok: true, text: `Connected: ${shownVersion(r.serverVersion)} (${Math.round(r.elapsedMs)} ms)${d.p.ssh ? " through the SSH tunnel" : ""}${found}${notes}`, key, listed };
      }
      // Refused for the database alone (PostgreSQL, CockroachDB): the server still listed the others, so the user can choose one.
      const listed = listDatabases && items?.length ? { items, note: r.databasesNote ?? null } : undefined;
      return { ok: false, text: [r.error || "Failed", listed?.note].filter(Boolean).join(" — "), key, cert: r.untrustedCertificate ?? undefined, listed };
    }
    return { ok: false, text: "Failed", key };
  };

  /**
   * Test connection. It also lists the server's databases for the Database field (an engine with one database per
   * connection has no list), and opens that list when the field still holds no name of the user's own, or when the
   * field's list button asked for it (`openList`).
   */
  const runTest = async (override?: Draft, { openList = false }: { openList?: boolean } = {}) => {
    if (!beginBusy("test")) return;
    setShowSummary(false);
    setTest(null);
    setCertOffer(null);
    setSaveConnectFailedKey(null);
    let activeKey = connKey;
    // Where focus was and how many edits were made when the test started (before a pasted string is read): "typing
    // during the test" is any edit since (a field, the password, the paste box) or focus moved into another text field.
    // Focus alone does not say it: WebKit (macOS) and the footer leave focus in the last field after a mouse click.
    const startFocus = document.activeElement;
    const startEdits = editsRef.current;
    try {
      const d = override ? { ...override, p: withDefaultHost(withName(override.p)) } : await draft();
      if (!d) return;
      activeKey = testKey(d.p, d.secret, sshSecret, [forget, sshForget]);
      const errs = profileFieldErrors(d.p);
      const bad = CONNECT_FIELDS.filter((f) => errs[f]);
      if (bad.length) {
        reveal(CONNECT_FIELDS, bad);
        return setTest({ ok: false, text: errs[bad[0]]!, key: activeKey });
      }
      const tunnel = sshProblems(d.p);
      if (tunnel.length) {
        reveal([], tunnel.map((x) => x.key));
        return setTest({ ok: false, text: tunnel[0].text, key: activeKey });
      }
      const res = await probe(d, hasDatabaseList(d.p));
      if (!mountedRef.current) return;
      if (!res.ok && res.cert) {
        setOpen((o) => ({ ...o, enc: true }));
        setCertOffer({ cert: res.cert, key: res.key, fromSaveConnect: false });
      }
      setTest({ ok: res.ok, text: res.text, key: res.key });
      if (!res.ok && !res.listed) setDbChoices(null); // a list read with settings that no longer connect is not offered again
      else if (res.listed) {
        const key = endpointKey(d.p);
        setDbChoices({ ...res.listed, key });
        // Test connection only loads the list (the field opens it on a click, owner's choice 2026-12-20); the field's
        // button asked for it to open. Decided on the fields as they are now, only while they still point at the server
        // that was listed, and never over typing the user did while the test ran (the list takes focus into the field).
        const now = pRef.current;
        const el = document.activeElement;
        const typing = editsRef.current !== startEdits || (isTextField(el) && el !== startFocus);
        if (openList && endpointKey(now) === key && !typing) {
          const seen = editsRef.current;
          requestAnimationFrame(() => mountedRef.current && editsRef.current === seen && setDbOpen(true));
        }
      }
    } catch (e) {
      if (mountedRef.current) setTest({ ok: false, text: (e as Error).message || "Failed", key: activeKey });
    } finally {
      endBusy();
    }
  };

  /** Validates a draft for Save / Save & Connect and returns the settled profile, or null after surfacing any issue. */
  const prepareForSave = (d: Draft, ackOverride: string | null): Profile | null => {
    // G1: a Group field the user never touched takes the profile's group as it is now (a rename while the editor was
    // open must not write the old name back and split the group).
    const draft = groupTouched || !existing ? d.p : { ...d.p, groupName: useProfiles.getState().byId(existing.id)?.groupName ?? null };
    // A name typed (or filled in) for another sign-in is not kept: the connection list would show it.
    const next = draft.auth === "none" && draft.username ? { ...draft, username: null } : draft;
    const list = problems(next, ackOverride);
    if (list.length) {
      setShowSummary(true);
      reveal(FIELD_ORDER, list.map((x) => x.key));
      return null;
    }
    if (next.passwordRetention === "duration" && (!Number.isInteger(next.passwordRetentionMinutes) || next.passwordRetentionMinutes! < 1 || next.passwordRetentionMinutes! > 525600)) {
      toast("warn", "Choose a duration from 1 minute to 365 days.");
      return null;
    }
    return next;
  };

  const commitSave = async (next: Profile, d: Draft, connectAfter: boolean) => {
    if (next.environment === "prod" && transportSummary(next).risk === "plain") toast("warn", "Production profile without encryption.");
    const needs = needsSecretFor(next.auth);
    const sshNeeds = !!next.ssh && next.ssh.auth !== "agent";
    const endpointChanged = !!existing && endpointKey(existing) !== endpointKey(next);
    const kindChanged = !!existing && needsSecretFor(existing.auth) && needs && secretKind(existing.auth) !== secretKind(next.auth);
    const sshKindChanged = !!existing?.ssh && !!next.ssh && existing.ssh.auth !== next.ssh.auth;
    // Typed text replaces the secret; an emptied box keeps it ("Leave it empty to keep the saved one") unless Forget
    // was chosen or the saved one is of another kind (a password is not a token).
    const secretArg = needs ? (d.touched && d.secret ? d.secret : forget || kindChanged || endpointChanged ? "" : null) : existing ? "" : null;
    const sshArg = sshNeeds ? (sshSecretTouched && sshSecret ? sshSecret : sshForget || sshKindChanged || endpointChanged ? "" : null) : "";
    const saved = await useProfiles.getState().save(next, secretArg, sshArg);
    onClose();
    if (connectAfter && onConnect) onConnect(saved);
    else onSaved?.(saved);
    // A new name or group changes nothing about the connection: no reconnect is needed for it.
    if (existing && useConnections.getState().servers[existing.id] && !identityOnlyChange(existing, next)) toast("info", "Saved. Reconnect to apply connection changes.");
    return true;
  };

  const handleSaveError = (e: unknown) => {
    // A refusal about one field (the sidecar's invalidProfile with data.field) is shown at that field.
    const created = (e as { savedProfile?: Profile }).savedProfile;
    if (created && !p.id) setP((x) => ({ ...x, id: created.id, createdAt: created.createdAt, updatedAt: created.updatedAt }));
    const field = (e as { data?: { field?: unknown } }).data?.field;
    const message = (e as Error).message;
    if (typeof field === "string" && (FIELD_ORDER as string[]).includes(field)) {
      setRefused({ field: field as FieldKey, message });
      reveal([], [field as FieldKey]);
    } else toast("error", message);
  };

  const save = async () => {
    if (!beginBusy("save")) return;
    try {
      const d = await draft();
      if (!d) return;
      const next = prepareForSave(d, ackFor);
      if (!next) return;
      await commitSave(next, d, false);
    } catch (e) {
      handleSaveError(e);
    } finally {
      endBusy();
    }
  };

  /** Verifies a new profile before saving while the typed password is still in memory; offers 1-click TLS recovery. */
  const saveAndConnect = async (override?: Draft, ackOverride: string | null = ackFor) => {
    if (!beginBusy("saveConnect")) return;
    setShowSummary(false);
    setTest(null);
    setCertOffer(null);
    setSaveConnectFailedKey(null);
    try {
      const d = override ? { ...override, p: withDefaultHost(withName(override.p)) } : await draft();
      if (!d) return;
      const candidate = prepareForSave(d, ackOverride);
      if (!candidate) return;
      if (!isLocal(candidate)) {
        const activeKey = testKey(candidate, d.secret, sshSecret, [forget, sshForget]);
        let res: { ok: boolean; text: string; key: string; cert?: TlsCertError };
        try {
          res = await probe({ ...d, p: candidate });
        } catch (probeErr) {
          if (mountedRef.current) {
            setSaveConnectFailedKey(activeKey);
            setTest({ ok: false, text: (probeErr as Error).message || "Failed", key: activeKey });
          }
          return;
        }
        if (!mountedRef.current) return;
        if (!res.ok) {
          if (res.cert) {
            setOpen((o) => ({ ...o, enc: true }));
            setCertOffer({ cert: res.cert, key: res.key, fromSaveConnect: true });
          } else {
            setSaveConnectFailedKey(res.key);
          }
          setTest({ ok: false, text: res.text, key: res.key });
          return;
        }
      }
      if (!mountedRef.current) return;
      await commitSave(candidate, d, true);
    } catch (e) {
      handleSaveError(e);
    } finally {
      endBusy();
    }
  };

  const applyCertRecovery = (action: "trust" | "switchMandatoryTrust" | "switchRequire" | "focusCa") => {
    if (busyRef.current) return;
    if (action === "focusCa") {
      setOpen((o) => ({ ...o, enc: true }));
      setCertOffer(null);
      setTest(null);
      setSaveConnectFailedKey(null);
      setFocusField("ca");
      return;
    }
    const fromSaveConnect = !!certOffer?.fromSaveConnect;
    const patch: Partial<Profile> = action === "trust"
      ? { trustCert: true }
      : action === "switchMandatoryTrust"
        ? { tlsMode: "mandatory", trustCert: true }
        : { tlsMode: knownEngine(p.engine) === "pg" || knownEngine(p.engine) === "cockroachDb" ? "default" : "require" };
    const nextP: Profile = { ...p, ...patch };
    // The user just explicitly confirmed trusting this certificate (including on Production): record that
    // acknowledgement for this exact transport so Save / Save & Connect doesn't stop them a second time.
    const confirmedKey = transportAckKey(nextP);
    setP(nextP);
    setAckFor(confirmedKey);
    setOpen((o) => ({ ...o, enc: true }));
    setCertOffer(null);
    setSaveConnectFailedKey(null);
    const nextDraft: Draft = { p: nextP, secret, touched: secretTouched };
    // Existing profile with a keyring-only DB or SSH secret: changing TLS moves endpointKey (PT3-1), so ask to re-enter rather than hitting EndpointRefusal.
    const dbBlocked = needsSecretFor(nextP.auth) && !(secretTouched && !!secret) && !forget && savedSecret !== false;
    const sshBlocked = !!nextP.ssh && nextP.ssh.auth !== "agent" && !(sshSecretTouched && !!sshSecret) && !sshForget && sshSaved !== false;
    if (existing && (dbBlocked || sshBlocked)) {
      setTest({ ok: false, text: "Encryption updated. Re-enter the password to test, or click Save.", key: testKey(nextP, secret, sshSecret, [forget, sshForget]) });
      return;
    }
    if (fromSaveConnect) void saveAndConnect(nextDraft, confirmedKey);
    else void runTest(nextDraft);
  };

  // Esc, Cancel, ✕ and a click outside all ask before typed changes are dropped.
  const tryClose = () => {
    if (busyRef.current) return;
    if (dirty) setConfirmDiscard(true);
    else onClose();
  };

  const remove = async () => {
    if (!existing) return;
    if (await confirmDeleteProfile(existing)) onClose();
  };

  const prodConfirmMode = useSettings((s) => s.prodConfirmations);
  // The pill's text in the environment's hue, fitted to 4.5:1 on its own tint over the dialog's header.
  useThemeKey();
  const tintText = (id: EnvironmentKind) => readableOnTint(`var(--q-env-${id})`, "var(--q-panel)", 0.14) ?? `var(--q-env-${id})`;
  const chipText = (id: EnvironmentKind) => readableOnTint(`var(--q-env-${id})`, "var(--q-panel)", 0.16) ?? `var(--q-env-${id})`;

  // A user name or database the user typed is kept; one still equal to the old engine's default was never typed, so it
  // follows the new engine (an engine with no default database leaves it empty). An engine on this computer starts at
  // its first location with no file; leaving one returns to a server with its defaults. A port that was the old
  // engine's default follows the new one.
  const pickEngine = (e: Engine) => {
    const t = ENGINE_TRAITS[e];
    const where = locationsOf(engineInfo, e);
    if (!where.includes("server")) {
      setAccess(null);
      set({ engine: e, location: where[0], file: null, auth: t.defaultAuth, host: null, port: null, username: null, databaseDefault: t.defaultDatabase, tlsMode: "default", trustCert: false, caPath: null, ssh: null });
      return;
    }
    const typed = typedOver(p);
    set({
      engine: e, auth: AUTH[e][0].id, tlsMode: "default", trustCert: false, caPath: null,
      username: typed.user ? p.username : t.defaultUser, databaseDefault: typed.database ? p.databaseDefault : t.defaultDatabase,
      port: p.port != null && p.port === traits.defaultPort ? null : p.port,
      ...(local ? { location: null, file: null, host: p.host ?? "", databaseDefault: t.defaultDatabase } : {}),
    });
  };
  const chooseEngine = (e: Engine) => {
    setPortOffer(null);
    if (!engineChosen || e !== p.engine) {
      setAnimated(true);
    }
    if (!engineChosen) {
      // The first choice starts from that engine's own defaults: nothing was typed into fields that were not shown yet
      // (the placeholder engine's user or database must not carry over); the environment, group and name stay.
      const where = locationsOf(engineInfo, e);
      const fresh = empty(e);
      setEngineChosen(true);
      setAccess(null);
      set({
        ...fresh, environment: p.environment, groupName: p.groupName, name: p.name, color: p.color,
        ...(where.includes("server") ? {} : { location: where[0], file: null, host: null }),
      });
      return;
    }
    if (e === p.engine) return;
    const t = ENGINE_TRAITS[e];
    const changes = [`sign-in is ${AUTH[e][0].label}`];
    if (locationsOf(engineInfo, e).includes("server") && !local) {
      const typed = typedOver(p);
      if (!typed.user && t.defaultUser) changes.push(`user is ${t.defaultUser}`);
      const kept = [p.host?.trim() ? "host" : null, typed.user ? "user" : null, typed.database ? t.databaseNoun : null].filter((x): x is string => !!x);
      if (kept.length) changes.push(`your ${joinWords(kept)} ${kept.length > 1 ? "were" : "was"} kept`);
    }
    setUndo({ before: p, access, text: `Switched to ${t.shortLabel}: ${changes.join("; ")}.` });
    pickEngine(e);
  };
  /** A database name of the user's own: typed (not the engine's default), or the one this saved profile already names. */
  function ownDatabase(x: Profile): boolean {
    return typedOver(x).database || (!!existing?.databaseDefault && x.databaseDefault === existing.databaseDefault);
  }
  /** Which of the current user and database the user typed (a value equal to this engine's default was not typed). */
  function typedOver(x: Profile) {
    const t = engineTraits(x.engine);
    return {
      user: !!x.username && x.username !== t.defaultUser,
      database: !!x.databaseDefault && x.databaseDefault !== t.defaultDatabase,
    };
  }
  // Undo puts back everything the switch changed: the fields and the picked file's access.
  const undoSwitch = () => {
    if (!undo) return;
    setP(undo.before);
    setAccess(undo.access);
    setRefused(null);
    setPortOffer(null);
    setUndo(null);
  };
  /** A tile on the first view: the engine is chosen and focus moves to its first field. */
  const pickFromTile = (e: Engine) => {
    chooseEngine(e);
    const where = locationsOf(engineInfo, e);
    setFocusField(where.includes("server") ? "host" : where[0] === "file" ? "file" : null);
  };

  const pickFile = async () => {
    try {
      const picked = await pickDatabaseFile();
      if (!picked) return;
      set({ location: "file", file: { grantId: picked.grantId, displayName: picked.name } });
      setAccess("readOnly");
    } catch (e) {
      toast("error", (e as Error).message || "Could not open the file.");
    }
  };

  const allowWrites = async () => {
    if (!p.file) return;
    try {
      // "Keep read-only" changes nothing in the shell: a grant whose writes were allowed before stays writable. So the
      // badge changes only on "Allow writes"; it never says Read-only about a grant it does not know to be (an existing
      // profile's editor opens without knowing).
      if (await requestWriteAccess(p.file.grantId)) setAccess("readWrite");
    } catch (e) {
      toast("error", (e as Error).message || "Could not change the file's access.");
    }
  };

  const setLocation = (l: LocationKind) => {
    setAccess(null);
    set({ location: l, file: l === "file" ? p.file : null });
  };

  const pickEnv = (e: EnvironmentKind) => {
    // Lowering a saved Production profile drops its guards: asked once, here.
    const was = existing?.environment ?? (start as { fromEnv?: EnvironmentKind }).fromEnv;
    if (was === "prod" && p.environment === "prod" && e !== "prod") return setLowerProd(e);
    set({ environment: e });
    setEnvChosen(true);
  };

  // A group never changes the environment (groups have no default environment): picking one only names it.
  const pickGroup = (value: string) => {
    set({ groupName: value || null });
    setGroupTouched(true);
  };
  // On leaving the field the name takes the spelling the sidecar will store: "payments " joins "Payments".
  const settleGroup = () => {
    const clean = cleanGroupName(p.groupName);
    if (clean.error) return setShown((cur) => new Set([...cur, "groupName"]));
    const next = findGroup(groups, clean.name)?.name ?? clean.name;
    if (next !== (p.groupName ?? null)) set({ groupName: next });
  };
  const choice = describeGroupChoice(groups, p.groupName, existing ? start.p.groupName : null);
  const groupHint = choice && { joins: choice.joins, text: choice.joins ? choice.text : `${choice.text} when you save` };
  const sortedGroups = useMemo(() => [...groups].sort((a, b) => compareGroupNames(a.name, b.name)), [groups]);

  const onHostPaste = (e: ClipboardEvent<HTMLInputElement>) => {
    const text = e.clipboardData.getData("text");
    if (!looksLikeConnectionString(text)) return;
    // Offered, never applied by itself: the text waits masked in the connection-string box.
    e.preventDefault();
    setConnStr(text);
    setPasteOpen(true);
    setPastedIntoHost(true);
  };
  const onHostBlur = () => {
    setHostBlurred(true);
    const split = p.host ? splitHostPort(p.host, p.engine) : null;
    if (!split) return;
    set({ host: split.host, port: split.port });
    setNote(`Moved ${split.port} from Host into Port.`);
  };
  const onPortBlur = () => {
    if (p.port != null) setShown((cur) => new Set([...cur, "port"]));
    const other = p.port == null || p.port === defaultPort ? undefined : offered.find((x) => x !== p.engine && ENGINE_TRAITS[x].defaultPort === p.port);
    setPortOffer(other ?? null);
  };

  // PostgreSQL and MySQL take a comma-separated failover list in Host (SQL Server's `host,port` is one server, and Cassandra's
  // list is refused).
  const hostList = !local && engineChosen && knownEngine(p.engine) !== "mssql" && !fields.oneNode ? (p.host ?? "").split(",").map((h) => h.trim()).filter(Boolean) : [];
  const prodWord = !local && engineChosen && p.environment !== "prod" ? looksLikeProduction(p.host, p.databaseDefault) : null;
  const prodKey = `${p.host}|${p.databaseDefault}`;
  const recent = useMemo(() => {
    const seen: Engine[] = [];
    for (const x of [...allProfiles].sort((a, b) => b.updatedAt - a.updatedAt)) if (!seen.includes(x.engine) && offered.includes(x.engine)) seen.push(x.engine);
    return seen.slice(0, 3);
  }, [allProfiles, offered.join()]); // eslint-disable-line react-hooks/exhaustive-deps

  const secretSaved = !!existing && savedSecret !== false && !kindChanged && !endpointChanged && !changeSecret && !secretTouched;
  const fileLocations = locationsOf(engineInfo, p.engine).filter((l) => l !== "server");
  const secretLabel = p.auth === "entraToken" ? "Access token" : "Password";
  // The Encryption row shows an unchecked certificate in warning colour (PostgreSQL's Require included); only
  // transportSummary's own tone opens the row by itself.
  const transportTone = ackNeeded || transport.risk ? "warn" : transport.tone;
  const reveal3 = animated ? "q-profile-reveal q-profile-reveal-3 " : "";

  const pasteBox = pasteOpen && (
    <div className="q-profile-reveal space-y-1.5">
      {pastedIntoHost && <p className="text-[11px] text-muted">That looks like a connection string, so it went here instead of into Host.</p>}
      <div className="flex items-center gap-2">
        <SecretInput
          className={`${INPUT} q-mono flex-1`} type="password" aria-label="Connection string" autoFocus autoComplete="off" spellCheck={false} data-no-enter-save
          value={connStr} placeholder={engineChosen ? fields.connectionStringExample : "Server=…;Database=…  or  postgres://…"}
          onValue={setConnStr}
          onPaste={(e) => {
            const text = e.clipboardData.getData("text");
            if (!text.trim()) return;
            e.preventDefault();
            setConnStr(text);
            void fillFromString(text);
          }}
          onKeyDown={(e) => {
            if (e.key === "Enter" && !e.nativeEvent.isComposing) {
              e.preventDefault();
              void fillFromString();
            }
          }}
        />
        <button type="button" className={`${BTN} shrink-0`} onClick={() => void fillFromString()} disabled={busy || !connStr.trim()}>Fill fields</button>
        <button type="button" className={`${BTN} shrink-0`} onClick={() => { setConnStr(""); setPasteOpen(false); setPastedIntoHost(false); }}>Cancel</button>
      </div>
      <p className="text-[11px] text-muted">Read once by the sidecar and cleared: its settings become the fields, the string is never stored.</p>
    </div>
  );

  const certOfferActive = !!certOffer && certOffer.key === connKey;
  const certIsProd = envChosen && p.environment === "prod";
  const selfSignedHost = !local && engineChosen && knownEngine(p.engine) === "mssql" && !p.trustCert && p.tlsMode !== "strict"
    && looksLikeSelfSignedMssqlHost(p.host, { includeSingleLabel: hostBlurred }) ? (p.host ?? "").trim() : null;
  const hasFeedbackDock = summary.length > 0 || certOfferActive || !!test;

  const dismissFeedback = () => {
    setTest(null);
    setCertOffer(null);
    setSaveConnectFailedKey(null);
  };

  // Full-width docked feedback strip above the footer: validation alerts, TLS certificate recovery, and test results.
  // Keeping rich/multi-line feedback out of the button row prevents cramped wrapping and mini-scrollbars.
  const feedbackDock = summary.length > 0 ? (
    <div
      role="status"
      aria-live="polite"
      data-testid="profile-feedback-dock"
      className="q-profile-reveal shrink-0 border-t px-5 py-2.5 text-[12px] leading-snug"
      style={{ borderColor: "color-mix(in srgb, var(--q-err) 35%, var(--q-line))", background: "color-mix(in srgb, var(--q-err) 7%, transparent)" }}
    >
      <div role="alert" className="flex items-start gap-2 text-err">
        <span className="mt-0.5 shrink-0"><Icon d={ICON.circleAlert} size={15} /></span>
        <span className="min-w-0 flex-1">
          <span className="font-semibold">{summary.length === 1 ? "1 thing needs" : `${summary.length} things need`} attention: </span>
          {summary.map((x, i) => (
            <span key={x.key}>
              {i > 0 && " · "}
              <button type="button" className="underline hover:no-underline text-left" onClick={() => reveal([], [x.key])}>{x.text}</button>
            </span>
          ))}
        </span>
      </div>
    </div>
  ) : certOfferActive && certOffer ? (
    <div
      role="status"
      aria-live="polite"
      data-testid="tls-cert-offer"
      className="q-profile-reveal shrink-0 border-t px-5 py-3 text-[12px] leading-snug"
      style={{
        borderColor: certIsProd ? "color-mix(in srgb, var(--q-env-prod) 45%, var(--q-line))" : "color-mix(in srgb, var(--q-warn) 45%, var(--q-line))",
        background: certIsProd ? "color-mix(in srgb, var(--q-env-prod) 7%, transparent)" : "color-mix(in srgb, var(--q-warn) 8%, transparent)",
      }}
    >
      <div className="flex items-start gap-2.5">
        <span className="mt-0.5 shrink-0" style={{ color: certIsProd ? "var(--q-env-prod)" : "var(--q-warn)" }}><Icon d={ICON.triangleAlert} size={15} /></span>
        <div className="flex-1 min-w-0 space-y-1.5">
          <div className="font-semibold text-fg">
            {certIsProd ? "Production server certificate is not trusted" : "Server certificate is not trusted"}{" "}
            <span className="font-normal q-mono text-[11px] text-muted">({escapeForDisplay(certOffer.cert.host)})</span>
          </div>
          <p className="text-fg">{escapeForDisplay(certOffer.cert.message)}</p>
          {certIsProd && (
            <p className="text-[11px]" style={{ color: "var(--q-env-prod)" }}>
              Continuing skips certificate verification on this Production connection (traffic remains TLS-encrypted).
            </p>
          )}
          {certOffer.cert.canSwitchToRequire && UNCHECKED_CERTIFICATE_NOTE[certOffer.cert.engine] && <p className="text-[11px] text-warn">{UNCHECKED_CERTIFICATE_NOTE[certOffer.cert.engine]}</p>}
          <div className="flex flex-wrap items-center gap-2 pt-0.5">
            {certOffer.cert.canTrustCert && (
              <button type="button" className={`${BTN} ${certIsProd ? "q-btn-danger" : "q-btn-primary"} h-7`} disabled={busy} onClick={() => applyCertRecovery("trust")}>
                {certIsProd
                  ? (certOffer.fromSaveConnect ? "Trust on Production & connect" : "Trust on Production & test again")
                  : (certOffer.fromSaveConnect ? "Trust certificate & connect" : "Trust server certificate & test again")}
              </button>
            )}
            {certOffer.cert.strictMode && (
              <button type="button" className={`${BTN} ${certIsProd ? "q-btn-danger" : "q-btn-primary"} h-7`} disabled={busy} onClick={() => applyCertRecovery("switchMandatoryTrust")}>
                {certIsProd
                  ? (certOffer.fromSaveConnect ? "Switch to Mandatory on Production & connect" : "Switch to Mandatory on Production & test again")
                  : (certOffer.fromSaveConnect ? "Switch to Mandatory & connect" : "Switch to Mandatory + trust")}
              </button>
            )}
            {certOffer.cert.supportsCaPath && (
              <button type="button" className={`${BTN} h-7`} disabled={busy} onClick={() => applyCertRecovery("focusCa")}>
                Set CA certificate
              </button>
            )}
            {certOffer.cert.canSwitchToRequire && (
              <button type="button" className={`${BTN} ${certIsProd ? "q-btn-danger" : ""} h-7`} disabled={busy} onClick={() => applyCertRecovery("switchRequire")}>
                {certIsProd
                  ? (certOffer.fromSaveConnect ? "Switch to Require on Production & connect" : "Switch to Require on Production & test again")
                  : (certOffer.fromSaveConnect ? "Switch to Require & connect" : "Switch to Require & test again")}
              </button>
            )}
            {certOffer.fromSaveConnect && (
              <button type="button" className="q-link min-h-6 text-[12px]" disabled={busy} onClick={() => void save()}>
                Save without connecting
              </button>
            )}
          </div>
        </div>
        <button type="button" className="q-icon-btn shrink-0" aria-label="Dismiss" title="Dismiss" onClick={dismissFeedback}>
          <Icon d={ICON.x} size={13} />
        </button>
      </div>
    </div>
  ) : test ? (
    <div
      role="status"
      aria-live="polite"
      data-testid="profile-feedback-dock"
      className="q-profile-reveal shrink-0 border-t px-5 py-2.5 text-[12px] leading-snug"
      style={
        testStale
          ? { borderColor: "var(--q-line)", background: "var(--q-panel-2)" }
          : test.ok
            ? { borderColor: "color-mix(in srgb, var(--q-ok) 35%, var(--q-line))", background: "color-mix(in srgb, var(--q-ok) 8%, transparent)" }
            : { borderColor: "color-mix(in srgb, var(--q-err) 35%, var(--q-line))", background: "color-mix(in srgb, var(--q-err) 7%, transparent)" }
      }
    >
      <div className={`flex items-start gap-2 ${testStale ? "text-muted" : test.ok ? "text-ok" : "text-err"}`}>
        <span className="shrink-0 mt-0.5"><Icon d={test.ok ? ICON.circleCheck : ICON.circleAlert} size={15} /></span>
        <div className="min-w-0 flex-1 select-text space-y-1">
          <div>{escapeForDisplay(test.text)}</div>
          {saveConnectFailedKey === connKey && !test.ok && (
            <div>
              <button type="button" className={`${BTN} h-6 text-fg`} disabled={busy} onClick={() => void save()}>Save without connecting</button>
            </div>
          )}
          {testStale && <div className="text-[11px]">Settings changed since this test. Test again.</div>}
        </div>
        <button type="button" className="q-icon-btn shrink-0" aria-label="Dismiss" title="Dismiss" onClick={dismissFeedback}>
          <Icon d={ICON.x} size={13} />
        </button>
      </div>
    </div>
  ) : null;

  return (
    <Modal
      title={
        <span className="flex items-center gap-2.5 min-w-0">
          {engineChosen && <EngineMark engine={p.engine} size={20} />}
          <span className="truncate text-[14px] font-semibold">{existing ? `Edit profile — ${existing.name}` : "New connection"}</span>
          {/* The environment is said by its own control; the pill only shows it at a glance. */}
          {envChosen && <span aria-hidden><EnvPill env={p.environment} text={tintText(p.environment)} /></span>}
        </span>
      }
      topRule={envChosen && p.environment === "prod" ? "var(--q-env-prod)" : undefined}
      onClose={tryClose}
      onEscape={() => {
        if (!confirmDiscard) return false;
        setConfirmDiscard(false);
        return true;
      }}
      onEnter={() => {
        if (!engineChosen) return;
        const a = document.activeElement as HTMLElement | null;
        if (a?.closest("[data-no-enter-save]") || (a instanceof HTMLInputElement && a.list) || confirmDiscard) return;
        void save();
      }}
      width={760}
      bodyClassName="flex flex-col min-h-0 h-[min(520px,calc(100vh-160px))]"
      footer={
        confirmDiscard ? (
          <>
            <span className="mr-auto self-center text-[12px] text-fg font-semibold">Discard your changes to this profile?</span>
            <button ref={keepRef} className={`${BTN} q-btn-primary`} onClick={() => setConfirmDiscard(false)}>Keep editing</button>
            <button className={`${BTN} text-err`} onClick={onClose}>Discard</button>
          </>
        ) : (
          <div className="flex items-center gap-2.5 w-full min-w-0">
            {existing && <button className={`${reveal3}${BTN} text-err shrink-0`} onClick={() => void remove()}>Delete</button>}
            {engineChosen && (
              <button className={`${reveal3}${BTN} shrink-0`} onClick={() => void runTest()} disabled={busy} aria-busy={busyAction === "test" || undefined}>
                <BusyButtonContent busy={busyAction === "test"} label="Test connection" busyLabel="Testing…" />
              </button>
            )}
            {hasFeedbackDock ? (
              <div className="flex-1" />
            ) : (
              <div role="status" aria-live="polite" className="flex-1 min-w-0 truncate px-1 text-[12px] text-muted">
                {engineChosen ? "Not tested yet. You can save without testing." : "Pick a server type to continue."}
              </div>
            )}
            <button className={`${BTN} shrink-0`} onClick={tryClose}>Cancel</button>
            {engineChosen && !existing && (
              <button className={`${reveal3}${BTN} shrink-0`} onClick={() => void save()} disabled={busy} aria-busy={busyAction === "save" || undefined}>
                <BusyButtonContent busy={busyAction === "save"} label="Save" busyLabel="Saving…" />
              </button>
            )}
            {engineChosen && !existing && (
              <button className={`${reveal3}${BTN} q-btn-primary shrink-0`} onClick={() => void saveAndConnect()} disabled={busy} aria-busy={busyAction === "saveConnect" || undefined}>
                <BusyButtonContent busy={busyAction === "saveConnect"} label="Save & Connect" busyLabel="Connecting…" />
              </button>
            )}
            {engineChosen && existing && (
              <button className={`${reveal3}${BTN} q-btn-primary shrink-0`} onClick={() => void save()} disabled={busy} aria-busy={busyAction === "save" || undefined}>
                <BusyButtonContent busy={busyAction === "save"} label="Save" busyLabel="Saving…" />
              </button>
            )}
          </div>
        )
      }
    >
      <div className="flex-1 min-h-0 overflow-auto px-5 py-4 space-y-4">
        <div className={GRID}>
          <span className={LABEL}>Server type</span>
          <div className="flex items-center gap-3 min-w-0">
            <div className="flex-1 min-w-0">
              <EngineSelect ref={refs.engine} value={engineChosen ? p.engine : null} options={offered} unavailable={unavailable} autoFocus={!engineChosen} onChange={chooseEngine} />
            </div>
            {engineChosen && !local && !pasteOpen && (
              <button type="button" className="q-link shrink-0 min-h-6 text-[12px]" onClick={() => setPasteOpen(true)}>Paste a connection string…</button>
            )}
          </div>
          {/* Notes about the last switch or pasted string: one live region, kept mounted so each note is announced. */}
          <div aria-live="polite" className="col-start-2 min-w-0">
            {undo && (
              <Note onDismiss={() => setUndo(null)} action={<button type="button" className="q-link min-h-6 px-1" onClick={undoSwitch}>Undo</button>}>
                {undo.text}
              </Note>
            )}
            {parsed && (
              <Note>
                <div className="text-fg">Read as {ENGINE_TRAITS[knownEngine(parsed.engine)].label}. Settings the string names replaced the fields; the rest kept their values.</div>
                {parsed.unknown.length > 0 && <div className="text-warn">Not recognised: {parsed.unknown.map(escapeForDisplay).join(", ")}</div>}
                {parsed.notApplied.length > 0 && <div>Not applied (Querithm sets or does not offer these): {parsed.notApplied.map(escapeForDisplay).join(", ")}</div>}
                {/* M3: a TLS setting the string names that is weaker than the engine's default */}
                {parsed.notes.map((n) => <div key={n} className="text-warn">{escapeForDisplay(n)}</div>)}
              </Note>
            )}
          </div>
          {engineChosen && !local && pasteOpen && <div className="col-start-2 mt-2 min-w-0">{pasteBox}</div>}
        </div>

        {!engineChosen ? (
          <div className="space-y-4">
            {pasteOpen ? pasteBox : (
              <button
                type="button" onClick={() => setPasteOpen(true)}
                className="w-full flex items-center gap-3 min-h-[52px] px-4 py-2 rounded-lg border border-dashed border-line-strong text-left hover:bg-hover"
              >
                <span className="text-accent shrink-0"><Icon d={ICON.clipboard} size={18} /></span>
                <span className="flex-1 min-w-0">
                  <span className="block text-[13px] font-medium text-fg">Paste a connection string</span>
                  <span className="block text-[12px] text-muted truncate">Server=…;Database=… or postgres://… — the server type is read from it; the string is never stored</span>
                </span>
              </button>
            )}
            <EngineTiles options={offered} unavailable={unavailable} recent={recent} infoOf={(e) => locationsOf(engineInfo, e)} onPick={pickFromTile} />
          </div>
        ) : local ? (
          <Section title="Database" className={animated ? "q-profile-reveal" : ""}>
            {locationOf(p) === "file" ? (
              <div className={`${GRID} items-start`}>
                <span className={`${LABEL} pt-3.5`}>File</span>
                <div className="space-y-2 min-w-0">
                  <div className="flex items-center gap-3 px-3.5 py-3 rounded-lg border border-line bg-panel-2">
                    <span className="text-accent shrink-0"><Icon d={ICON.database} size={20} /></span>
                    <span id={`${fid}-file-name`} className={`flex-1 min-w-0 truncate q-mono text-[12px] ${p.file ? "text-fg font-medium" : "text-muted"}`} data-testid="picked-file">
                      {p.file ? (p.file.displayName ?? "Picked file") : "No file picked"}
                    </span>
                    {access && <Badge tone={access === "readWrite" ? "warn" : "ok"}>{access === "readWrite" ? "Writes allowed" : "Read-only"}</Badge>}
                  </div>
                  <div className="flex flex-wrap items-center gap-2.5">
                    <button type="button" ref={refs.file} className={BTN} onClick={() => void pickFile()} aria-describedby={[`${fid}-file-name`, fieldError("file") ? errId("file") : ""].filter(Boolean).join(" ")}>{p.file ? "Re-pick file…" : "Pick file…"}</button>
                    {p.file && <button type="button" className={BTN} onClick={() => void allowWrites()}>Allow writes…</button>}
                    {fileLocations.includes("memory") && (
                      <>
                        <span className="text-[12px] text-muted">or</span>
                        <button type="button" className="q-link min-h-6 text-[12px]" onClick={() => setLocation("memory")}>Use an in-memory database instead</button>
                      </>
                    )}
                  </div>
                  {errorLine("file")}
                  <p className="text-[11px] text-muted">Querithm reads only the file you pick here, read-only until you allow writes.</p>
                </div>
              </div>
            ) : (
              <div className={`${GRID} items-start`}>
                <span className={LABEL}>In-memory</span>
                <div className="space-y-1.5 min-w-0">
                  <p className="text-[12px] text-fg leading-snug">Each tab gets its own empty database, and it is gone when the tab closes. Nothing is written to disk.</p>
                  {fileLocations.includes("file") && (
                    <button type="button" className="q-link min-h-6 text-[12px]" onClick={() => setLocation("file")}>Use a database file instead</button>
                  )}
                </div>
              </div>
            )}
          </Section>
        ) : (
          <>
            <Section title="Connection" className={animated ? "q-profile-reveal" : ""}>
              <div className={`${GRID} items-start`}>
                <label htmlFor={`${fid}-host`} className={`${LABEL} h-8 flex items-center`}>Host</label>
                <div className="min-w-0">
                  <div className="grid grid-cols-[minmax(0,1fr)_auto_96px] items-center gap-x-2.5">
                    <input
                      id={`${fid}-host`} ref={refs.host} className={`${INPUT} q-mono`} value={p.host ?? ""} onChange={(e) => { set({ host: e.target.value }); setNote(null); setHostBlurred(false); }} placeholder="localhost"
                      title="Empty: localhost" autoComplete="off" spellCheck={false} onPaste={onHostPaste} onBlur={onHostBlur}
                      {...invalidProps("host", fields.instanceNames || fields.oneNode ? `${fid}-host-hint` : undefined)}
                    />
                    <label htmlFor={`${fid}-port`} className={LABEL}>Port</label>
                    <input
                      id={`${fid}-port`} ref={refs.port} className={`${INPUT} q-mono`} type="number" min={1} max={65535} step={1} inputMode="numeric"
                      placeholder={defaultPort == null ? "" : String(defaultPort)} value={p.port == null || Number.isNaN(p.port) ? "" : p.port}
                      // A number the field cannot read ("1e" while typing) is kept as invalid, never silently the default.
                      onChange={(e) => set({ port: e.target.value ? Number(e.target.value) : e.target.validity?.badInput ? NaN : null })}
                      onWheel={(e) => (e.target as HTMLInputElement).blur()}
                      onBlur={onPortBlur}
                      {...invalidProps("port")}
                    />
                  </div>
                  {hostList.length > 1 && (
                    <span className="block mt-1.5 text-[11px] text-warn">
                      This profile names {hostList.length} servers; the driver tries them in order and may connect to the last one, {escapeForDisplay(hostList[hostList.length - 1])}.
                    </span>
                  )}
                  {fields.instanceNames && <span id={`${fid}-host-hint`} className="block mt-1.5 text-[11px] text-muted">Server name, host\instance, or tcp:host</span>}
                  {fields.oneNode && <span id={`${fid}-host-hint`} className="block mt-1.5 text-[11px] text-muted">Querithm uses only this node. If it goes down, choose another.</span>}
                  {note && <span className="block mt-1.5 text-[11px] text-muted">{note}</span>}
                  {errorLine("host")}
                  {errorLine("port")}
                </div>
              </div>
              {portOffer && (
                <div className="pl-[148px]">
                  <Offer>
                    <span>{p.port} is the usual {ENGINE_TRAITS[portOffer].shortLabel} port.</span>
                    <button type="button" className={`${BTN} h-6`} onClick={() => { const port = p.port; chooseEngine(portOffer); set({ port }); }}>Switch to {ENGINE_TRAITS[portOffer].shortLabel}</button>
                    <button type="button" className="q-link min-h-6" onClick={() => setPortOffer(null)}>Keep {traits.shortLabel}</button>
                  </Offer>
                </div>
              )}
              {selfSignedHost && selfSignedDismissed !== selfSignedHost && !certOfferActive && (
                <div className="pl-[148px]">
                  <Offer warn={certIsProd}>
                    <span>{certIsProd ? "This Production server likely uses a self-signed certificate." : "This server likely uses a self-signed certificate."}</span>
                    <button
                      type="button"
                      className={`${BTN} ${certIsProd ? "q-btn-danger" : ""} h-6`}
                      onClick={() => {
                        const nextP = { ...p, trustCert: true };
                        set({ trustCert: true });
                        if (certIsProd) setAckFor(transportAckKey(nextP));
                        setOpen((o) => ({ ...o, enc: true }));
                      }}
                    >
                      {certIsProd ? "Trust on Production" : "Trust server certificate"}
                    </button>
                    <button type="button" className="q-link min-h-6" onClick={() => setSelfSignedDismissed(selfSignedHost)}>Dismiss</button>
                  </Offer>
                </div>
              )}
              {oracle && p.tlsMode !== "disable" && p.port === 1521 && (
                <p className="q-profile-reveal pl-[148px] text-[11px] text-warn" data-q-oracle-port>
                  1521 is usually the plain TCP listener; TCPS listens on 2484 unless the server says otherwise. Use the server&apos;s TCPS port, or choose TCP under Encryption.
                </p>
              )}
              {oracle ? (
                <div className={`${GRID} items-start`}>
                  <label htmlFor={`${fid}-db`} className={`${LABEL} h-8 flex items-center`}>{oracleSid ? "SID" : "Service name"}</label>
                  <div className="min-w-0 space-y-1">
                    <DatabaseField
                      inputProps={{ id: `${fid}-db`, ref: refs.service, className: `${INPUT} q-mono`, placeholder: oracleSid ? "ORCL" : "FREEPDB1", "aria-required": true, ...invalidProps("service") }}
                      value={p.databaseDefault ?? ""} onType={(v) => set({ databaseDefault: v || null })}
                      choices={null} loading={false} open={false} onOpenChange={() => {}} onLoad={() => {}} onPick={() => {}}
                      unavailable={`An Oracle connection reaches one ${oracleSid ? "instance" : "service"}, so there is no list to choose from. Type the ${oracleSid ? "SID" : "service name"}.`}
                    />
                    {errorLine("service")}
                    <Check checked={oracleSid} onChange={(v) => set({ options: { ...(p.options ?? {}), [ORACLE_SID_OPTION]: String(v) } })}>Connect by SID (older servers without a service name)</Check>
                  </div>
                </div>
              ) : (
                <Row label={noun === "keyspace" ? "Keyspace" : "Database"} htmlFor={`${fid}-db`} hint={dbHint && <span data-q-db-hint>{dbHint}</span>} hintId={`${fid}-db-hint`}>
                  <DatabaseField
                    inputProps={{ id: `${fid}-db`, className: `${INPUT} q-mono`, placeholder: traits.defaultDatabase ?? (noun === "keyspace" ? "(none)" : "(login default)"), "aria-describedby": dbHint ? `${fid}-db-hint` : undefined }}
                    value={p.databaseDefault ?? ""} onType={(v) => set({ databaseDefault: v || null })}
                    // MySQL's depends on the server's system (lower_case_table_names), so there only the exact name is marked.
                    ignoreCase={p.engine === "mssql" || p.engine === "tiDb"}
                    noun={noun} choices={dbList} loading={busyAction === "test"} open={dbOpen && !!dbList} onOpenChange={setDbOpen}
                    onLoad={() => void runTest(undefined, { openList: true })} onPick={(name) => set({ databaseDefault: name })}
                  />
                </Row>
              )}
            </Section>

            <Section title="Sign in" className={animated ? "q-profile-reveal q-profile-reveal-1" : ""}>
              <Row label="Method" htmlFor={AUTH[p.engine].length > 1 ? `${fid}-auth` : undefined}>
                {AUTH[p.engine].length > 1 ? (
                  <select id={`${fid}-auth`} aria-label="Sign in" className={`${INPUT} q-select max-w-[320px]`} value={p.auth} onChange={(e) => set({ auth: e.target.value as AuthKind })}>
                    {AUTH[p.engine].map((a) => (
                      <option key={a.id} value={a.id}>{a.label}</option>
                    ))}
                  </select>
                ) : (
                  <span id={`${fid}-auth`} className="h-8 flex items-center text-[13px] text-fg">{AUTH[p.engine][0].label}</span>
                )}
              </Row>
              {AUTH_UNAVAILABLE[knownEngine(p.engine)].length > 0 && (
                <ul className="pl-[148px] text-[11px] text-muted space-y-0.5" data-q-auth-unavailable>
                  {AUTH_UNAVAILABLE[knownEngine(p.engine)].map((a) => (
                    <li key={a.label}><span className="text-fg">{a.label}</span>: {a.reason}</li>
                  ))}
                </ul>
              )}
              {p.auth !== "windows" && p.auth !== "entraDeviceCode" && p.auth !== "none" ? (
                <Row label={p.auth === "entraInteractive" ? "User (optional hint)" : "User name"} htmlFor={`${fid}-user`}>
                  <input id={`${fid}-user`} className={`${INPUT} q-mono max-w-[320px]`} value={p.username ?? ""} onChange={(e) => set({ username: e.target.value })} autoComplete="off" spellCheck={false} />
                </Row>
              ) : (
                <p className="pl-[148px] text-[12px] text-muted">{p.auth === "windows" ? "Signs in as your Windows account." : p.auth === "none" ? "Connects without a user name and password." : "Signs in with a code shown when connecting."}</p>
              )}
              {needsSecret && (
                <Row label={secretLabel} htmlFor={secretSaved ? undefined : `${fid}-secret`}>
                  {secretSaved ? (
                    <div className="h-8 flex items-center gap-3 min-w-0 text-[12px]">
                      {forget ? (
                        <>
                          <span className="text-warn">Forgotten when you save.</span>
                          <button type="button" className="q-link min-h-6" onClick={() => setForget(false)}>Undo</button>
                        </>
                      ) : (
                        <>
                          <span className="text-ok truncate">Saved in the OS keyring</span>
                          <button type="button" className="q-link min-h-6" onClick={() => setChangeSecret(true)}>Change</button>
                          <button type="button" className="q-link min-h-6" onClick={() => setForget(true)}>Forget</button>
                        </>
                      )}
                    </div>
                  ) : (
                    <div className="relative max-w-[320px]">
                      <SecretInput
                        id={`${fid}-secret`} className={INPUT} style={{ paddingRight: 36 }} type={showSecret ? "text" : "password"} autoComplete="new-password" spellCheck={false}
                        value={secret} autoFocus={changeSecret && !secretTouched}
                        onValue={(v) => {
                          setSecret(v);
                          setSecretTouched(true);
                          setForget(false);
                        }}
                      />
                      <button
                        type="button"
                        className="q-icon-btn absolute right-1 top-1/2 -translate-y-1/2 w-7 h-6"
                        title={showSecret ? "Hide" : "Show"}
                        // A fixed name with the pressed state: "Show password, pressed" means it is shown.
                        aria-label={`Show ${p.auth === "entraToken" ? "token" : "password"}`}
                        data-layout-adornment
                        aria-pressed={showSecret}
                        onClick={() => setShowSecret((v) => !v)}
                      >
                        <Icon d={showSecret ? ICON.eyeOff : ICON.eye} size={15} />
                      </button>
                    </div>
                  )}
                  {endpointChanged && !kindChanged && savedSecret !== false && needsSecretFor(existing!.auth) && (
                    <span className="block mt-1.5 text-[11px] text-warn">
                      The connection settings changed, so the saved {secretKind(existing!.auth) === "token" ? "token" : "password"} is not sent to them: type it again, or leave it empty to be asked when connecting.
                    </span>
                  )}
                  {kindChanged && (
                    <span className="block mt-1.5 text-[11px] text-warn">
                      The saved {secretKind(existing!.auth) === "token" ? "token" : "password"} is not used as {p.auth === "entraToken" ? "an access token" : "a password"}: enter one, or leave it empty to be asked when connecting.
                    </span>
                  )}
                  {existing && savedSecret !== false && changeSecret && !kindChanged && (
                    <span className="block mt-1.5 text-[11px] text-muted">
                      Leave it empty to keep the saved one. <button type="button" className="q-link min-h-6" onClick={() => { setChangeSecret(false); setSecret(""); setSecretTouched(false); }}>Keep saved</button>
                    </span>
                  )}
                </Row>
              )}
              {needsSecret && (
                <Row label="Remember" hint={retentionHint(p.passwordRetention)} hintId={`${fid}-retention-hint`}>
                  <PasswordRetention profile={p} onChange={set} compact describedBy={`${fid}-retention-hint`} />
                </Row>
              )}
              {existing && needsSecretFor(existing.auth) && !needsSecret && savedSecret !== false && (
                <p className="pl-[148px] text-[11px] text-warn">The saved {secretKind(existing.auth) === "token" ? "token" : "password"} is removed when you save, because this sign-in needs none.</p>
              )}
            </Section>
          </>
        )}

        {engineChosen && (
          <>
            <Section title="Profile" className={animated ? "q-profile-reveal q-profile-reveal-2" : ""}>
              <EnvironmentPicker
                fid={fid} value={envChosen ? p.environment : null} onChange={pickEnv} firstRef={refs.environment} tint={chipText}
                invalid={summary.some((x) => x.key === "environment")} errorId={errId("environment")}
                after={
                  <>
                    {envChosen && p.environment === "prod" && (
                      <p className="q-profile-reveal flex items-start gap-2 text-[12px] text-fg leading-snug">
                        <span className="mt-px shrink-0" style={{ color: "var(--q-env-prod)" }}><Icon d={ICON.shield} size={14} /></span>
                        {prodEnvHint(prodConfirmMode)}
                      </p>
                    )}
                    {prodWord && prodDismissed !== prodKey && (
                      <Offer>
                        <span>The address contains “{prodWord}”. Is this Production?</span>
                        <button type="button" className={`${BTN} h-6`} onClick={() => pickEnv("prod")}>Mark as Production</button>
                        <button type="button" className="q-link min-h-6" onClick={() => setProdDismissed(prodKey)}>It isn’t</button>
                      </Offer>
                    )}
                    {lowerProd && (
                      <Offer warn>
                        <span className="text-fg">Lower this profile from Production to {envLabel[lowerProd]}? Its tabs lose the Production guards.</span>
                        <button type="button" className={`${BTN} h-6`} onClick={() => { set({ environment: lowerProd }); setEnvChosen(true); setLowerProd(null); }}>Lower it</button>
                        <button type="button" className="q-link min-h-6" onClick={() => setLowerProd(null)}>Keep Production</button>
                      </Offer>
                    )}
                  </>
                }
              />
              <div className={`${GRID} items-start`}>
                <label htmlFor={`${fid}-name`} className={`${LABEL} h-8 flex items-center`}>Name</label>
                <div className="min-w-0">
                  <div className="grid grid-cols-[minmax(0,1fr)_auto_minmax(0,200px)] items-center gap-x-2.5">
                    <input
                      id={`${fid}-name`} ref={refs.name} className={`${INPUT} ${nameTouched ? "" : "text-muted"}`} aria-required value={name} placeholder={suggestedName(p)}
                      onChange={(e) => { set({ name: e.target.value }); setNameTouched(true); }}
                      aria-description={nameTouched ? undefined : "Suggested from the connection; type to change it."}
                      {...invalidProps("name")}
                    />
                    <label htmlFor={`${fid}-group`} className={LABEL}>Group</label>
                    <input
                      id={`${fid}-group`} ref={refs.groupName} className={INPUT} list={`${fid}-groups`} value={p.groupName ?? ""} placeholder="No group"
                      onChange={(e) => pickGroup(e.target.value)} onBlur={settleGroup}
                      {...invalidProps("groupName", groupHint ? `${fid}-group-hint` : undefined)}
                    />
                    <datalist id={`${fid}-groups`}>
                      {sortedGroups.map((g) => (
                        <option key={g.name} value={g.name} label={`${g.members} connection${g.members === 1 ? "" : "s"}`} />
                      ))}
                    </datalist>
                  </div>
                  {errorLine("name")}
                  {errorLine("groupName")}
                  {!fieldError("groupName") && groupHint && (
                    <span id={`${fid}-group-hint`} className="flex items-center gap-1.5 mt-1.5 text-[11px] text-muted">
                      <Icon d={groupHint.joins ? ICON.check : ICON.plus} size={12} />
                      {groupHint.text}
                    </span>
                  )}
                </div>
              </div>
            </Section>

            <Section title="Advanced" className={animated ? "q-profile-reveal q-profile-reveal-3" : ""}>
              <div>
                {!local && (
                  <Disclosure id={`${fid}-enc`} title="Encryption" summary={transport.text} tone={transportTone} open={open.enc} onToggle={() => setOpen((o) => ({ ...o, enc: !o.enc }))}>
                    <Row label="Mode" htmlFor={`${fid}-tls`}>
                      <select id={`${fid}-tls`} className={`${INPUT} q-select`} value={p.tlsMode} onChange={(e) => set({ tlsMode: e.target.value as TlsMode })} aria-label="Encryption">
                        {TLS[p.engine].map((t) => (
                          <option key={t.id} value={t.id}>{t.label}</option>
                        ))}
                      </select>
                    </Row>
                    {fields.trustServerCertificate ? (
                      <Row label="Certificate" hint={p.trustCert ? <span className="q-profile-reveal text-warn">The server certificate is not validated: anyone on the network path could pose as this server. Use only for development servers.</span> : undefined} hintId={`${fid}-trust-hint`}>
                        <Check checked={p.trustCert} onChange={(v) => set({ trustCert: v })} describedBy={p.trustCert ? `${fid}-trust-hint` : undefined}>Trust server certificate</Check>
                      </Row>
                    ) : (p.tlsMode === "verifyCa" || p.tlsMode === "verifyFull" || (fields.caWithDefault && p.tlsMode === "default") || !!p.caPath) && (
                      <Row label="CA certificate" htmlFor={`${fid}-ca`} hint={`Used by ${fields.caWithDefault ? "Default, " : ""}Verify CA and Verify full.`} hintId={`${fid}-ca-hint`}>
                        <input id={`${fid}-ca`} ref={refs.ca} className={`${INPUT} q-mono`} value={p.caPath ?? ""} onChange={(e) => set({ caPath: e.target.value || null })} placeholder="/etc/ssl/certs/root.crt" aria-describedby={`${fid}-ca-hint`} />
                      </Row>
                    )}
                    {transport.risk === "plain" && <p className="q-profile-reveal pl-[148px] text-[11px] text-warn">The password and every result cross the network as plain text.</p>}
                    {transport.risk === "unchecked" && UNCHECKED_CERTIFICATE_NOTE[knownEngine(p.engine)] && <p className="q-profile-reveal pl-[148px] text-[11px] text-warn">{UNCHECKED_CERTIFICATE_NOTE[knownEngine(p.engine)]}</p>}
                    {needsTransportAck(p) && (
                      <div className="q-profile-reveal pl-[148px]">
                        <label className="flex items-center gap-2 px-2.5 py-2 rounded-md border text-[12px] font-semibold cursor-pointer" style={{ color: "var(--q-env-prod)", borderColor: "var(--q-env-prod)", background: "color-mix(in srgb, var(--q-env-prod) 7%, transparent)" }}>
                          <input ref={refs.ack} type="checkbox" checked={ack} onChange={(e) => setAckFor(e.target.checked ? transportAckKey(p) : null)} />
                          I accept that this Production connection {transport.risk === "plain" ? "is not encrypted" : "does not check the server certificate"}
                        </label>
                      </div>
                    )}
                  </Disclosure>
                )}
                {!local && (
                  <SshSection
                    id={`${fid}-ssh`} open={open.ssh} onToggle={() => setOpen((o) => ({ ...o, ssh: !o.ssh }))}
                    ssh={p.ssh ?? null}
                    onChange={(ssh) => set({ ssh })}
                    secret={sshSecret}
                    onSecret={(v) => {
                      setSshSecret(v);
                      setSshSecretTouched(true);
                      setSshForget(false);
                    }}
                    saved={!!existing?.ssh && !sshSecretTouched && sshSaved !== false && !sshKindChanged && !endpointChanged}
                    hostRef={refs.sshHost} userRef={refs.sshUser}
                    forget={sshForget}
                    onForget={existing?.ssh && sshSaved !== false ? setSshForget : undefined}
                  />
                )}
                <Disclosure
                  id={`${fid}-time`} title={local ? "Timeout" : "Timeouts"} open={open.time} onToggle={() => setOpen((o) => ({ ...o, time: !o.time }))}
                  summary={[!local ? `Connect ${p.timeoutS ?? 15} s` : null, `queries ${p.commandTimeoutS ? `${p.commandTimeoutS} s` : "no limit"}`].filter(Boolean).join(" · ")}
                >
                  {!local && (
                    <Row label="Connect timeout" htmlFor={`${fid}-connect-timeout`}>
                      <span className="inline-flex"><NumberField id={`${fid}-connect-timeout`} value={p.timeoutS ?? 15} min={1} max={600} unit="seconds" width={96} onCommit={(n) => set({ timeoutS: n })} /></span>
                    </Row>
                  )}
                  <Row label="Command timeout" htmlFor={`${fid}-command-timeout`} hint="0 = no limit" hintId={`${fid}-command-timeout-hint`}>
                    <span className="inline-flex"><NumberField id={`${fid}-command-timeout`} value={p.commandTimeoutS ?? 0} min={0} max={86400} unit="seconds" width={96} describedBy={`${fid}-command-timeout-hint`} onCommit={(n) => set({ commandTimeoutS: n })} /></span>
                  </Row>
                </Disclosure>
                {!local && traits.consistency && (
                  <Disclosure id={`${fid}-level`} title="Consistency" summary={consistency} open={open.level} onToggle={() => setOpen((o) => ({ ...o, level: !o.level }))}>
                    <Row
                      label="Level" htmlFor={`${fid}-consistency`} hintId={`${fid}-consistency-hint`}
                      hint={consistency === "ANY" ? <span className="text-warn">{ANY_WARNING}</span> : "How many replicas must answer before a statement counts as done."}
                    >
                      <select
                        id={`${fid}-consistency`} className={`${INPUT} q-select`} value={consistency} aria-describedby={`${fid}-consistency-hint`}
                        onChange={(e) => {
                          const { [CONSISTENCY_OPTION]: _, ...rest } = p.options ?? {};
                          set({ options: e.target.value === DEFAULT_CONSISTENCY ? (Object.keys(rest).length ? rest : null) : { ...rest, [CONSISTENCY_OPTION]: e.target.value } });
                        }}
                      >
                        {CONSISTENCY_LEVELS.map((l) => (
                          <option key={l.id} value={l.id}>{l.label}</option>
                        ))}
                      </select>
                    </Row>
                  </Disclosure>
                )}
                {!local && (fields.multiSubnetFailover || fields.applicationIntent) && (
                  <Disclosure
                    id={`${fid}-avail`} title="Availability" open={open.avail} onToggle={() => setOpen((o) => ({ ...o, avail: !o.avail }))}
                    summary={[
                      p.options?.applicationIntent === "readOnly" ? "Read-only intent" : null,
                      p.options?.multiSubnetFailover === "true" ? "multi-subnet failover" : null,
                    ].filter(Boolean).join(" · ") || "Read-write · single subnet"}
                  >
                    {fields.applicationIntent && (
                      <Row label="Intent">
                        <Check checked={p.options?.applicationIntent === "readOnly"} onChange={(v) => set({ options: { ...(p.options ?? {}), applicationIntent: v ? "readOnly" : "readWrite" } })}>Read-only intent</Check>
                      </Row>
                    )}
                    {fields.multiSubnetFailover && (
                      <Row label="Failover">
                        <Check checked={p.options?.multiSubnetFailover === "true"} onChange={(v) => set({ options: { ...(p.options ?? {}), multiSubnetFailover: String(v) } })}>Multi-subnet failover</Check>
                      </Row>
                    )}
                  </Disclosure>
                )}
              </div>
            </Section>
          </>
        )}
      </div>
      {feedbackDock}
    </Modal>
  );
}

const INPUT = "q-input w-full h-8";
/** The dialog's buttons: one size for the footer and the rows. */
const BTN = "q-btn h-[30px] px-3.5 text-[12px]";
/** One label column for every row, folded rows included. */
const GRID = "grid grid-cols-[132px_minmax(0,1fr)] items-center gap-x-4";
const LABEL = "text-[12px] text-muted";

function joinWords(words: string[]): string {
  return words.length < 2 ? words.join("") : `${words.slice(0, -1).join(", ")} and ${words[words.length - 1]}`;
}

/** A titled group of rows (Connection, Sign in, Profile, Advanced): a heading screen readers can jump to. */
function Section({ title, className = "", children }: { title: string; className?: string; children: ReactNode }) {
  const id = useId();
  return (
    <section className={`space-y-2.5 ${className}`}>
      <h3 id={id} className="flex items-center gap-2.5 text-[11px] font-semibold tracking-[0.06em] uppercase text-muted">
        {title}
        <span aria-hidden className="flex-1 h-px bg-line" />
      </h3>
      {children}
    </section>
  );
}

const SSH_AUTH: { id: SshAuthKind; label: string }[] = [
  { id: "privateKey", label: "Key file" },
  { id: "password", label: "Password" },
];

/**
 * SSH tunnel settings: the bastion, the user and how to sign in. The server's host and port above are as the bastion
 * sees it. The password / key passphrase goes to the OS keyring; Forget waits for Save.
 */
function SshSection({ id, open, onToggle, ssh, onChange, secret, onSecret, saved, forget, onForget, hostRef, userRef }: {
  id: string; open: boolean; onToggle: () => void; hostRef?: RefObject<HTMLInputElement | null>; userRef?: RefObject<HTMLInputElement | null>;
  ssh: SshSettings | null; onChange: (ssh: SshSettings | null) => void; secret: string; onSecret: (v: string) => void; saved: boolean; forget: boolean; onForget?: (v: boolean) => void;
}) {
  const on = !!ssh;
  const set = (patch: Partial<SshSettings>) => onChange({ ...(ssh ?? { host: "", port: 22, username: "", auth: "privateKey", keyPath: null }), ...patch });
  const browse = async () => {
    const { open } = await import("@tauri-apps/plugin-dialog");
    const path = await open({ multiple: false, title: "SSH private key" });
    if (typeof path === "string") set({ keyPath: path });
  };
  // An older profile may hold the agent sign-in, which is not supported yet: it stays listed for it, with the warning.
  const auths = ssh?.auth === "agent" ? [...SSH_AUTH, { id: "agent" as SshAuthKind, label: "SSH agent (not supported yet)" }] : SSH_AUTH;
  const secretHint = forget ? <span className="text-warn">The saved one is forgotten when you save.</span> : saved ? "Leave empty to keep the one saved in the OS keyring." : ssh?.auth === "privateKey" ? "Only if the key is protected." : undefined;
  return (
    <Disclosure id={id} title="SSH tunnel" open={open} onToggle={onToggle} summary={on ? `Through ${ssh!.host || "bastion"}` : "Off"} tone={on ? "ok" : "muted"}>
      <Row label="Tunnel">
        <Check checked={on} onChange={(v) => onChange(v ? { host: "", port: 22, username: "", auth: "privateKey", keyPath: null } : null)}>Connect through an SSH bastion</Check>
      </Row>
      {on && (
        <div className="q-profile-reveal space-y-2.5">
          <Row label="Bastion" htmlFor={`${id}-host`} hint="With a tunnel, Host above is the address as the bastion sees it (e.g. db.internal or localhost)." hintId={`${id}-host-hint`}>
            <div className="flex items-center gap-2">
              <input id={`${id}-host`} ref={hostRef} className={INPUT} value={ssh!.host} placeholder="bastion.example.com" onChange={(e) => set({ host: e.target.value })} aria-required aria-describedby={`${id}-host-hint`} />
              <NumberField id={`${id}-port`} label="SSH port" value={ssh!.port ?? 22} min={1} max={65535} width={84} onCommit={(n) => set({ port: n })} />
            </div>
          </Row>
          <Row label="User" htmlFor={`${id}-user`}>
            <input id={`${id}-user`} ref={userRef} className={`${INPUT} max-w-[320px]`} value={ssh!.username} placeholder="deploy" onChange={(e) => set({ username: e.target.value })} aria-required />
          </Row>
          <Row label="Sign in with" htmlFor={`${id}-auth`} hint={ssh!.auth === "agent" ? <span className="text-warn">SSH agent sign-in is not supported yet; choose a key file or a password.</span> : undefined} hintId={`${id}-auth-hint`}>
            <select id={`${id}-auth`} className={`${INPUT} q-select max-w-[320px]`} value={ssh!.auth} onChange={(e) => set({ auth: e.target.value as SshAuthKind })} aria-describedby={ssh!.auth === "agent" ? `${id}-auth-hint` : undefined}>
              {auths.map((a) => <option key={a.id} value={a.id}>{a.label}</option>)}
            </select>
          </Row>
          {ssh!.auth === "privateKey" && (
            <div className="q-profile-reveal">
              <Row label="Key file" htmlFor={`${id}-key`} hint="OpenSSH, PEM or PuTTY format. The path is saved; the key is read when connecting." hintId={`${id}-key-hint`}>
                <div className="flex gap-2">
                  <input id={`${id}-key`} className={`${INPUT} q-mono`} value={ssh!.keyPath ?? ""} placeholder="/home/me/.ssh/id_ed25519" onChange={(e) => set({ keyPath: e.target.value || null })} aria-describedby={`${id}-key-hint`} />
                  {isTauri && <button type="button" className={BTN} onClick={() => void browse()}>Browse…</button>}
                </div>
              </Row>
            </div>
          )}
          {ssh!.auth !== "agent" && (
            <Row label={ssh!.auth === "password" ? "Password" : "Passphrase"} htmlFor={`${id}-secret`} hint={secretHint} hintId={`${id}-secret-hint`}>
              <div className="flex gap-2 items-center">
                <SecretInput id={`${id}-secret`} className={`${INPUT} max-w-[320px]`} type="password" value={secret} autoComplete="off" onValue={onSecret} aria-describedby={secretHint ? `${id}-secret-hint` : undefined} />
                {onForget && saved && <button type="button" className={`${BTN} shrink-0`} onClick={() => onForget(!forget)}>{forget ? "Undo forget" : "Forget saved"}</button>}
              </div>
            </Row>
          )}
        </div>
      )}
    </Disclosure>
  );
}

/** Querithm's own engine mark: we draw our own marks rather than vendors' trademarked logos. */
function EngineMark({ engine, size }: { engine: Engine; size: number }) {
  return <EngineLogo engine={engine} size={size} decorative />;
}

// Ordered along the usual promotion path; only Prod adds guards (§6).
const ENVS: { id: EnvironmentKind; label: string }[] = [
  { id: "local", label: "Local" },
  { id: "dev", label: "Dev" },
  { id: "test", label: "Test" },
  { id: "staging", label: "Staging" },
  { id: "prod", label: "Prod" },
];

function prodEnvHint(mode: ProdConfirmMode): string {
  if (mode === "strict") return "Production: tabs and the status bar are painted, and Querithm asks before the first query, destructive statements, grid edits and imports.";
  if (mode === "off") return "Production: tabs and the status bar are painted. Production confirmations are turned off in Settings.";
  return "Production: tabs and the status bar are painted, and Querithm asks before destructive statements, grid edits and imports (SELECT runs without asking).";
}

/** The header's environment pill, shown once an environment is chosen. */
function EnvPill({ env, text }: { env: EnvironmentKind; text?: string }) {
  const v = `var(--q-env-${env})`;
  return (
    <span
      className="shrink-0 inline-flex items-center gap-1.5 h-[22px] px-2.5 rounded-full text-[11px] font-semibold"
      style={{ color: text, background: `color-mix(in srgb, ${v} 14%, transparent)`, border: `1px solid color-mix(in srgb, ${v} 35%, transparent)` }}
    >
      <span className="w-1.5 h-1.5 rounded-full" style={{ background: v }} />
      {envLabel[env]}
    </span>
  );
}

/**
 * The five environments as toggle buttons, all visible: nothing is chosen until the user picks (a hidden default was
 * how Production got saved as Dev). Arrow keys only move focus, never choose, so no key press lands on Prod by itself;
 * the chosen one shows a check mark as well as its colour.
 */
function EnvironmentPicker({ fid, value, onChange, firstRef, tint, invalid, errorId, after }: {
  fid: string; value: EnvironmentKind | null; onChange: (e: EnvironmentKind) => void; firstRef: RefObject<HTMLButtonElement | null>;
  tint: (e: EnvironmentKind) => string; invalid: boolean; errorId: string; after: ReactNode;
}) {
  const move = (e: KeyboardEvent<HTMLDivElement>) => {
    if (!["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End"].includes(e.key)) return;
    const list = [...e.currentTarget.querySelectorAll<HTMLButtonElement>("button")];
    const i = list.indexOf(document.activeElement as HTMLButtonElement);
    if (i < 0) return;
    e.preventDefault();
    const back = e.key === "ArrowLeft" || e.key === "ArrowUp";
    list[e.key === "Home" ? 0 : e.key === "End" ? list.length - 1 : Math.min(list.length - 1, Math.max(0, i + (back ? -1 : 1)))].focus();
  };
  return (
    <div className={`${GRID} items-start`}>
      <span id={`${fid}-env-label`} className={`${LABEL} h-8 flex items-center`}>Environment</span>
      <div className="space-y-2 min-w-0">
        <div
          role="group" aria-labelledby={`${fid}-env-label`} aria-invalid={invalid || undefined} aria-describedby={invalid ? errorId : undefined} onKeyDown={move}
          className={`inline-flex flex-wrap gap-1.5 rounded-lg ${invalid ? "p-[3px] border border-err" : ""}`}
        >
          {ENVS.map((e, i) => {
            const on = value === e.id;
            const v = `var(--q-env-${e.id})`;
            return (
              <button
                key={e.id} ref={i === 0 ? firstRef : undefined} type="button" aria-pressed={on} aria-label={e.id === "prod" ? "Prod (Production)" : e.label}
                onClick={() => onChange(e.id)}
                className={`inline-flex items-center gap-1.5 h-[30px] px-3 rounded-md border text-[12px] ${on ? "font-semibold" : "border-line bg-panel-2 text-fg hover:bg-hover"}`}
                style={on ? { color: tint(e.id), background: `color-mix(in srgb, ${v} 16%, transparent)`, borderColor: v } : undefined}
              >
                {on ? <Icon d={ICON.check} size={13} /> : <span aria-hidden className="w-2 h-2 rounded-full" style={{ background: v }} />}
                {e.label}
              </button>
            );
          })}
        </div>
        {invalid && <span id={errorId} className="flex items-start gap-1.5 text-[11px] text-err"><span className="mt-px shrink-0"><Icon d={ICON.circleAlert} size={12} /></span>Choose which environment this is. Nothing is picked for you.</span>}
        {after}
      </div>
    </div>
  );
}

/**
 * The first view of a new profile: every offered engine as a tile, grouped by where its databases live. One tab stop
 * per tile; arrow keys move between them and Enter or a click picks one. An engine the sidecar cannot run here is
 * shown with its reason and cannot be picked.
 */
function EngineTiles({ options, unavailable, recent, infoOf, onPick }: {
  options: Engine[]; unavailable: Partial<Record<Engine, string>>; recent: Engine[]; infoOf: (e: Engine) => LocationKind[]; onPick: (e: Engine) => void;
}) {
  const id = useId();
  const server = options.filter((e) => infoOf(e).includes("server"));
  const files = options.filter((e) => !infoOf(e).includes("server"));
  const move = (ev: KeyboardEvent<HTMLDivElement>) => {
    if (!["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End"].includes(ev.key)) return;
    const list = [...ev.currentTarget.querySelectorAll<HTMLButtonElement>("button[data-q-engine-tile]")];
    const i = list.indexOf(document.activeElement as HTMLButtonElement);
    if (i < 0) return;
    ev.preventDefault();
    const step = ev.key === "ArrowDown" ? 3 : ev.key === "ArrowUp" ? -3 : ev.key === "ArrowLeft" ? -1 : 1;
    list[ev.key === "Home" ? 0 : ev.key === "End" ? list.length - 1 : Math.min(list.length - 1, Math.max(0, i + step))].focus();
  };
  const sub = (e: Engine) => {
    const t = ENGINE_TRAITS[e];
    const where = infoOf(e);
    const base = where.includes("server")
      ? knownEngine(e) === "oracle" ? "TCPS 2484 · service name" : `Port ${t.defaultPort}`
      : where.includes("memory") ? "File or in-memory" : "File on this computer";
    return recent.includes(e) ? `${base} · recent` : base;
  };
  const group = (key: string, title: string, list: Engine[]) => list.length > 0 && (
    <div role="group" aria-labelledby={`${id}-${key}`} className="space-y-2">
      <span id={`${id}-${key}`} className="block text-[11px] font-semibold tracking-[0.06em] uppercase text-muted">{title}</span>
      <div className="grid grid-cols-3 gap-2.5">
        {list.map((e) => (
          <button
            key={e} type="button" data-q-engine-tile={e} aria-disabled={unavailable[e] ? true : undefined}
            aria-describedby={`${id}-${e}-sub`}
            onClick={() => !unavailable[e] && onPick(e)}
            className={`flex items-center gap-3 min-h-[60px] px-3.5 py-2 rounded-lg border border-line bg-panel-2 text-left ${unavailable[e] ? "opacity-60 cursor-not-allowed" : "hover:bg-hover hover:border-line-strong"}`}
          >
            <EngineMark engine={e} size={28} />
            <span className="min-w-0">
              <span className="block text-[13px] font-medium text-fg truncate">{ENGINE_TRAITS[e].label}</span>
              <span id={`${id}-${e}-sub`} className="block text-[12px] text-muted leading-snug" data-q-engine-unavailable={unavailable[e] ? true : undefined}>{unavailable[e] ?? sub(e)}</span>
            </span>
          </button>
        ))}
      </div>
    </div>
  );
  return (
    <div className="space-y-4" onKeyDown={move}>
      {group("server", "On a server", server)}
      {group("file", "File on this computer", files)}
    </div>
  );
}

// Lucide-style outline glyphs, inlined so the app stays offline.
const ICON = {
  check: <path d="M20 6 9 17l-5-5" />,
  plus: <path d="M12 5v14M5 12h14" />,
  chevronDown: <path d="m6 9 6 6 6-6" />,
  chevronRight: <path d="m9 18 6-6-6-6" />,
  search: <><circle cx="11" cy="11" r="8" /><path d="m21 21-4.3-4.3" /></>,
  info: <><circle cx="12" cy="12" r="10" /><path d="M12 16v-4" /><path d="M12 8h.01" /></>,
  eye: <><path d="M2.062 12.348a1 1 0 0 1 0-.696 10.75 10.75 0 0 1 19.876 0 1 1 0 0 1 0 .696 10.75 10.75 0 0 1-19.876 0" /><circle cx="12" cy="12" r="3" /></>,
  x: <><path d="M18 6 6 18" /><path d="m6 6 12 12" /></>,
  circleCheck: <><circle cx="12" cy="12" r="10" /><path d="m9 12 2 2 4-4" /></>,
  circleAlert: <><circle cx="12" cy="12" r="10" /><line x1="12" x2="12" y1="8" y2="12" /><line x1="12" x2="12.01" y1="16" y2="16" /></>,
  triangleAlert: <><path d="m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3" /><path d="M12 9v4" /><path d="M12 17h.01" /></>,
  clipboard: <><rect width="8" height="4" x="8" y="2" rx="1" /><path d="M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2" /></>,
  database: <><ellipse cx="12" cy="5" rx="9" ry="3" /><path d="M3 5v14a9 3 0 0 0 18 0V5" /><path d="M3 12a9 3 0 0 0 18 0" /></>,
  shield: <path d="M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z" />,
  eyeOff: <><path d="M10.733 5.076a10.744 10.744 0 0 1 11.205 6.575 1 1 0 0 1 0 .696 10.747 10.747 0 0 1-1.444 2.49" /><path d="M14.084 14.158a3 3 0 0 1-4.242-4.242" /><path d="M17.479 17.499a10.75 10.75 0 0 1-15.417-5.151 1 1 0 0 1 0-.696 10.75 10.75 0 0 1 4.446-5.143" /><path d="m2 2 20 20" /></>,
};

function Icon({ d, size = 16 }: { d: ReactNode; size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} strokeLinecap="round" strokeLinejoin="round" aria-hidden>
      {d}
    </svg>
  );
}

/**
 * A folded group of rarely changed settings: a heading whose button names only the group, with its one-line state
 * (warning colour included) as the button's description. The panel exists only while open, and so does aria-controls.
 */
function Disclosure({ id, title, summary, tone = "muted", open, onToggle, children }: { id: string; title: string; summary: string; tone?: "ok" | "warn" | "muted"; open: boolean; onToggle: () => void; children: ReactNode }) {
  return (
    <div className="border-b border-line last:border-b-0">
      <h4 className="m-0 font-normal">
        <button
          type="button" aria-expanded={open} aria-controls={open ? `${id}-panel` : undefined} aria-describedby={`${id}-summary`} onClick={onToggle}
          className="w-full grid grid-cols-[132px_minmax(0,1fr)_16px] items-center gap-x-4 min-h-[36px] text-left rounded hover:bg-hover"
        >
          <span className="text-[13px] font-semibold text-fg">{title}</span>
          {/* Out of the name (the title alone names the button), read as its description. */}
          <span id={`${id}-summary`} aria-hidden className={`flex items-center gap-1.5 min-w-0 text-[12px] ${tone === "warn" ? "text-warn" : tone === "ok" ? "text-ok" : "text-muted"}`}>
            {tone === "warn" && <><span className="shrink-0"><Icon d={ICON.triangleAlert} size={13} /></span><span className="sr-only">⚠ </span></>}
            <span className="truncate">{summary}</span>
          </span>
          <span className={`text-muted transition-transform ${open ? "rotate-90" : ""}`}><Icon d={ICON.chevronRight} size={14} /></span>
        </button>
      </h4>
      {open && <div id={`${id}-panel`} className="q-profile-reveal pt-1 pb-3 space-y-2.5">{children}</div>}
    </div>
  );
}

/** A one-line note under Server type (a switch to undo, a pasted string's result). */
function Note({ children, action, onDismiss }: { children: ReactNode; action?: ReactNode; onDismiss?: () => void }) {
  return (
    <div className="q-profile-reveal flex items-start gap-2 mt-1.5 text-[12px] text-muted leading-snug">
      <span className="mt-px shrink-0 text-accent"><Icon d={ICON.info} size={14} /></span>
      <div className="flex-1 min-w-0 space-y-0.5 select-text">{children}</div>
      {action}
      {onDismiss && (
        <button type="button" className="q-icon-btn shrink-0 -my-1" aria-label="Dismiss" title="Dismiss" onClick={onDismiss}>
          <Icon d={ICON.x} size={13} />
        </button>
      )}
    </div>
  );
}

function Offer({ children, warn = false }: { children: ReactNode; warn?: boolean }) {
  return (
    <div className={`q-profile-reveal flex flex-wrap items-center gap-x-2.5 gap-y-1 px-2.5 py-1.5 rounded-md border border-dashed text-[12px] text-muted ${warn ? "border-warn" : "border-line-strong"}`}>
      {children}
    </div>
  );
}

/**
 * One labelled row: the label in the left column, the control on the right, a hint under the control. The hint is never
 * part of the label (it would join the control's name); pass `hintId` and point the control's aria-describedby at it.
 */
function Row({ label, htmlFor, hint, hintId, children }: { label: string; htmlFor?: string; hint?: ReactNode; hintId?: string; children: ReactNode }) {
  return (
    <div className={GRID}>
      {htmlFor ? <label htmlFor={htmlFor} className={LABEL}>{label}</label> : <span className={LABEL}>{label}</span>}
      <div className="min-w-0">{children}</div>
      {hint && <span id={hintId} className="col-start-2 mt-1.5 text-[11px] text-muted">{hint}</span>}
    </div>
  );
}

function Check({ checked, onChange, describedBy, children }: { checked: boolean; onChange: (v: boolean) => void; describedBy?: string; children: ReactNode }) {
  return (
    <label className="inline-flex items-center gap-2 min-h-8 text-[13px] text-fg cursor-pointer">
      <input type="checkbox" checked={checked} onChange={(e) => onChange(e.target.checked)} aria-describedby={describedBy} /> {children}
    </label>
  );
}

function Badge({ tone, children }: { tone: "ok" | "warn"; children: ReactNode }) {
  return <span className={`shrink-0 px-2.5 h-[22px] inline-flex items-center rounded-full border text-[11px] font-medium ${tone === "ok" ? "border-ok/50 bg-ok/10 text-ok" : "border-warn/50 bg-warn/10 text-warn"}`}>{children}</span>;
}

/** Server types grouped by where their databases live, filtered by name or alias. */
function engineMatches(options: Engine[], query: string): Engine[] {
  const q = query.trim().toLowerCase();
  const hit = options.filter((e) => !q || `${ENGINE_TRAITS[e].label} ${ENGINE_TRAITS[e].shortLabel} ${e} ${FIELDS[e].aliases}`.toLowerCase().includes(q));
  const server = (e: Engine) => ENGINE_TRAITS[e].locations.includes("server");
  return [...hit.filter(server), ...hit.filter((e) => !server(e))];
}

/**
 * Server-type picker: a button showing the chosen type (or "Choose a server type…"), opening a searchable list grouped
 * into server and file engines, so it stays usable as engines are added. Escape is left to it while open (see Modal).
 */
const EngineSelect = ({ ref, value, options, unavailable = {}, onChange, autoFocus }: {
  ref: RefObject<HTMLButtonElement | null>; value: Engine | null; autoFocus?: boolean; options: Engine[];
  /** Engines the sidecar cannot run on this computer (O6): listed, never chosen, with the reason. */
  unavailable?: Partial<Record<Engine, string>>;
  onChange: (e: Engine) => void;
}) => {
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [active, setActive] = useState(0);
  const [pos, setPos] = useState<{ left: number; width: number; top?: number; bottom?: number }>({ left: 0, width: 0 });
  const pop = useRef<HTMLDivElement>(null);
  const id = useId();
  const list = engineMatches(options, query);
  const current = value ? ENGINE_TRAITS[value] : null;

  const show = () => {
    const r = ref.current!.getBoundingClientRect();
    const h = Math.min(options.length * 32 + 90, 340);
    const below = window.innerHeight - r.bottom;
    setPos(below < h + 8 && r.top > below ? { left: r.left, width: r.width, bottom: window.innerHeight - r.top + 4 } : { left: r.left, width: r.width, top: r.bottom + 4 });
    setQuery("");
    setActive(Math.max(0, value ? engineMatches(options, "").indexOf(value) : 0));
    setOpen(true);
  };
  const close = (refocus = true) => {
    setOpen(false);
    if (refocus) ref.current?.focus();
  };
  const choose = (e: Engine) => {
    if (unavailable[e]) return;
    close();
    onChange(e);
  };

  useEffect(() => {
    if (!open) return;
    const away = (e: Event) => {
      if (!ref.current?.contains(e.target as Node) && !pop.current?.contains(e.target as Node)) setOpen(false);
    };
    const resize = () => setOpen(false);
    window.addEventListener("mousedown", away, true);
    window.addEventListener("scroll", away, true);
    window.addEventListener("resize", resize);
    return () => {
      window.removeEventListener("mousedown", away, true);
      window.removeEventListener("scroll", away, true);
      window.removeEventListener("resize", resize);
    };
  }, [open, ref]);

  const activeEngine = list[active];
  useEffect(() => {
    if (open && activeEngine) document.getElementById(`${id}-opt-${activeEngine}`)?.scrollIntoView({ block: "nearest" });
  }, [open, activeEngine, id]);

  const onButtonKey = (e: KeyboardEvent) => {
    if (["ArrowDown", "ArrowUp", "Enter", " "].includes(e.key)) {
      e.preventDefault();
      if (!open) show();
    }
  };
  const onSearchKey = (e: KeyboardEvent) => {
    const move = (to: number) => {
      e.preventDefault();
      setActive(Math.min(list.length - 1, Math.max(0, to)));
    };
    if (e.key === "ArrowDown") move(active + 1);
    else if (e.key === "ArrowUp") move(active - 1);
    else if (e.key === "Home") move(0);
    else if (e.key === "End") move(list.length - 1);
    else if (e.key === "Enter") {
      e.preventDefault();
      if (list[active]) choose(list[active]);
    } else if (e.key === "Escape") {
      e.preventDefault();
      close();
    } else if (e.key === "Tab") close(false);
  };

  // Options grouped under their heading (APG listbox with groups): the heading names the group for screen readers.
  const groupsOf = [
    { title: "On a server", items: list.filter((e) => ENGINE_TRAITS[e].locations.includes("server")) },
    { title: "File on this computer", items: list.filter((e) => !ENGINE_TRAITS[e].locations.includes("server")) },
  ].filter((g) => g.items.length);
  return (
    <>
      <button
        ref={ref}
        type="button"
        role="combobox"
        aria-label="Server type"
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-controls={`${id}-list`}
        autoFocus={autoFocus}
        onClick={() => (open ? close(false) : show())}
        onKeyDown={onButtonKey}
        className={`${INPUT} flex items-center gap-2 text-left ${open ? "border-accent" : ""}`}
      >
        {current && value ? (
          <>
            <EngineMark engine={value} size={16} />
            <span className="truncate font-semibold">{current.label}</span>
            <span className="flex-1 truncate text-[11px] text-muted">{current.locations.includes("server") ? `Server · default port ${current.defaultPort}` : "File on this computer"}</span>
          </>
        ) : (
          <span className="flex-1 truncate text-muted">Choose a server type…</span>
        )}
        <span className="text-muted"><Icon d={ICON.chevronDown} size={14} /></span>
      </button>
      {open && (
        <div ref={pop} className="q-popover-in fixed z-50 rounded-md border border-line bg-panel shadow-xl p-1.5 flex flex-col gap-1" style={pos}>
          <div className="relative">
            <span className="absolute left-2 top-1/2 -translate-y-1/2 text-muted"><Icon d={ICON.search} size={13} /></span>
            <input
              className="q-input w-full h-7 pl-7" autoFocus role="combobox" aria-expanded="true" aria-controls={`${id}-list`} aria-label="Search server types"
              aria-activedescendant={list[active] ? `${id}-opt-${list[active]}` : undefined} aria-autocomplete="list" data-no-enter-save
              placeholder={`Search ${options.length} server types`} value={query} onChange={(e) => { setQuery(e.target.value); setActive(0); }} onKeyDown={onSearchKey}
            />
          </div>
          <ul id={`${id}-list`} role="listbox" aria-label="Server type" className="max-h-[260px] overflow-auto">
            {groupsOf.map((g) => (
              <li key={g.title} role="group" aria-labelledby={`${id}-g-${g.title.length}`}>
                <div id={`${id}-g-${g.title.length}`} role="presentation" className="px-2.5 pt-1.5 pb-0.5 text-[11px] font-semibold tracking-wider uppercase text-muted">{g.title}</div>
                <ul role="presentation">
                  {g.items.map((e) => {
                    const i = list.indexOf(e);
                    return (
                      <li
                        key={e}
                        id={`${id}-opt-${e}`}
                        role="option"
                        aria-selected={e === value}
                        aria-disabled={unavailable[e] ? true : undefined}
                        aria-describedby={unavailable[e] ? `${id}-why-${e}` : undefined}
                        title={unavailable[e]}
                        onMouseEnter={() => setActive(i)}
                        onMouseDown={(ev) => ev.preventDefault()}
                        onClick={() => choose(e)}
                        className={`flex items-center gap-2.5 min-h-[32px] px-2.5 rounded text-[12px] ${unavailable[e] ? "cursor-not-allowed text-muted" : "cursor-pointer text-fg"} ${i === active ? "bg-hover" : ""}`}
                      >
                        <EngineMark engine={e} size={18} />
                        <span className="flex-1 min-w-0">
                          <span className="block truncate">{ENGINE_TRAITS[e].label}</span>
                          {unavailable[e] && <span id={`${id}-why-${e}`} className="block text-[11px] leading-snug whitespace-normal" data-q-engine-unavailable>{unavailable[e]}</span>}
                        </span>
                        {e === value && <span className="text-accent"><Icon d={ICON.check} size={14} /></span>}
                      </li>
                    );
                  })}
                </ul>
              </li>
            ))}
            {!list.length && <li role="presentation" className="px-2.5 py-2 text-[12px] text-muted">No server type matches “{query}”.</li>}
          </ul>
        </div>
      )}
    </>
  );
};

