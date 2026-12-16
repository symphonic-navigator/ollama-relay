import { useState } from "react";
import { api, type AdminUser, type Publication, type User } from "../../api";
import { CopyButton, ErrorNote } from "../../components/Bits";
import { ago, dateTime } from "../../format";
import { useResource } from "../../hooks";

type Invite = {
  id: string;
  createdAt: string;
  expiresAt: string;
  usedAt: string | null;
  usedBy: string | null;
  admin: boolean;
  label: string | null;
  aliases: string[];
  hasPassword: boolean;
  status: string;
};

type LinkInfo = { title: string; link: string; expiresAt: string; passwordProtected?: boolean };

function LinkBox({ title, link, expiresAt, passwordProtected }: LinkInfo) {
  return (
    <div className="my-3 rounded-lg border border-amber-700 bg-amber-950/30 p-4">
      <div className="mb-2 text-sm font-medium text-amber-300">{title}</div>
      <div className="flex flex-wrap items-center gap-2">
        <code className="min-w-0 flex-1 break-all rounded bg-slate-950 px-2 py-1 font-mono text-xs select-all">{link}</code>
        <CopyButton text={link} />
      </div>
      <div className="mt-2 text-xs text-slate-400">
        Single use, valid until {dateTime(expiresAt)}. Send it by hand; the relay does not send e-mail.
        {passwordProtected && " The link asks for the invite password: send that over a different channel."}
      </div>
    </div>
  );
}

/** New invite: an optional label (admin only), aliases granted on redemption and an optional password. */
function InviteForm({ onCreated, run }: { onCreated: (l: LinkInfo) => void; run: (f: () => Promise<unknown>) => Promise<void> }) {
  const pubs = useResource<Publication[]>("/mgmt/admin/publications");
  const [label, setLabel] = useState("");
  const [admin, setAdmin] = useState(false);
  const [aliases, setAliases] = useState<string[]>([]);
  const [password, setPassword] = useState("");
  const available = [...new Set((pubs.data ?? []).map((p) => p.alias))].sort();

  const toggle = (a: string) => setAliases((xs) => (xs.includes(a) ? xs.filter((x) => x !== a) : [...xs, a]));

  return (
    <form
      className="mb-4 space-y-3 rounded-lg border border-slate-800 p-3"
      onSubmit={(e) => {
        e.preventDefault();
        run(async () => {
          const r = await api.post<{ link: string; expiresAt: string }>("/mgmt/admin/invites", {
            admin,
            label: label.trim() || null,
            aliases,
            password: password || null,
          });
          onCreated({ title: label.trim() ? `Invite link for ${label.trim()}` : "Invite link", passwordProtected: !!password, ...r });
          setLabel("");
          setAdmin(false);
          setAliases([]);
          setPassword("");
        });
      }}
    >
      <div className="grid gap-3 sm:grid-cols-2">
        <div>
          <label className="label" htmlFor="inv-label">Label</label>
          <input
            id="inv-label"
            className="input"
            maxLength={80}
            placeholder="Who is it for? Only admins see this."
            value={label}
            onChange={(e) => setLabel(e.target.value)}
          />
        </div>
        <div>
          <label className="label" htmlFor="inv-pass">Invite password (optional)</label>
          <input
            id="inv-pass"
            className="input"
            type="password"
            autoComplete="new-password"
            placeholder="At least 8 characters"
            value={password}
            onChange={(e) => setPassword(e.target.value)}
          />
        </div>
      </div>
      <div>
        <div className="label">Grant on sign-up</div>
        {available.length === 0 ? (
          <p className="text-xs text-slate-500">Nothing is published yet.</p>
        ) : (
          <div className="flex flex-wrap gap-x-4 gap-y-1">
            {available.map((a) => (
              <label key={a} className="flex items-center gap-1 font-mono text-sm text-slate-300">
                <input type="checkbox" className="accent-amber-500" checked={aliases.includes(a)} onChange={() => toggle(a)} /> {a}
              </label>
            ))}
          </div>
        )}
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <label className="flex items-center gap-1 text-sm text-slate-300">
          <input type="checkbox" checked={admin} onChange={(e) => setAdmin(e.target.checked)} /> as admin
        </label>
        <button className="btn-primary">New invite link</button>
      </div>
    </form>
  );
}

export function UsersPage({ self }: { self: User }) {
  const users = useResource<AdminUser[]>("/mgmt/admin/users");
  const invites = useResource<Invite[]>("/mgmt/admin/invites");
  const [link, setLink] = useState<LinkInfo | null>(null);
  const [error, setError] = useState<string | null>(null);

  const run = async (f: () => Promise<unknown>) => {
    setError(null);
    try {
      await f();
      users.reload();
      invites.reload();
    } catch (e) {
      setError((e as Error).message);
    }
  };

  return (
    <div className="space-y-4">
      <h1 className="h1">Users</h1>
      <ErrorNote error={error ?? users.error} />
      {link && <LinkBox {...link} />}
      <div className="card overflow-x-auto">
        <table className="table">
          <thead>
            <tr>
              <th>User</th>
              <th>Role</th>
              <th>Status</th>
              <th>Keys</th>
              <th>Last login</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {users.data?.map((u) => (
              <tr key={u.id}>
                <td>
                  <span className="font-mono">{u.username}</span>
                  {u.inviteLabel && <div className="text-xs text-slate-500">{u.inviteLabel}</div>}
                </td>
                <td>{u.isAdmin ? "admin" : "user"}</td>
                <td>
                  {u.disabled ? <span className="text-red-400">disabled</span> : "active"}
                  {u.mustChangePassword && <span className="ml-1 text-xs text-slate-500">(must change password)</span>}
                </td>
                <td>{u.apiKeys}</td>
                <td title={dateTime(u.lastLoginAt)}>{ago(u.lastLoginAt)}</td>
                <td>
                  {u.id !== self.id && (
                    <div className="flex flex-wrap justify-end gap-1">
                      <button className="btn py-0.5" onClick={() => run(() => api.patch(`/mgmt/admin/users/${u.id}`, { disabled: !u.disabled }))}>
                        {u.disabled ? "Enable" : "Disable"}
                      </button>
                      <button className="btn py-0.5" onClick={() => run(() => api.patch(`/mgmt/admin/users/${u.id}`, { isAdmin: !u.isAdmin }))}>
                        {u.isAdmin ? "Make user" : "Make admin"}
                      </button>
                      <button
                        className="btn py-0.5"
                        onClick={() =>
                          run(async () => {
                            const r = await api.post<{ link: string; expiresAt: string }>(`/mgmt/admin/users/${u.id}/reset`);
                            setLink({ title: `Password reset link for ${u.username}`, ...r });
                          })
                        }
                      >
                        Reset link
                      </button>
                      <button
                        className="btn-danger py-0.5"
                        onClick={() =>
                          confirm(`Delete ${u.username}? Account, keys, grants and sessions are removed. Usage history stays.`) &&
                          run(() => api.del(`/mgmt/admin/users/${u.id}`))
                        }
                      >
                        Delete
                      </button>
                    </div>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      <div className="card">
        <h2 className="h2">Invites</h2>
        <InviteForm onCreated={setLink} run={run} />
        <table className="table">
          <thead>
            <tr>
              <th>Label</th>
              <th>Created</th>
              <th>Status</th>
              <th>Role</th>
              <th>Grants</th>
              <th>Used by</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {invites.data?.map((i) => (
              <tr key={i.id}>
                <td>
                  {i.label ?? <span className="text-slate-500">–</span>}
                  {i.hasPassword && (
                    <span className="ml-1 text-xs text-amber-400" title="Protected by an invite password">
                      (password)
                    </span>
                  )}
                </td>
                <td title={dateTime(i.createdAt)}>{ago(i.createdAt)}</td>
                <td>{i.status}</td>
                <td>{i.admin ? "admin" : "user"}</td>
                <td className="font-mono text-xs">{i.aliases.length ? i.aliases.join(", ") : "–"}</td>
                <td>{i.usedBy ?? "–"}</td>
                <td className="text-right">
                  {i.status === "open" && (
                    <button className="btn-danger py-0.5" onClick={() => run(() => api.del(`/mgmt/admin/invites/${i.id}`))}>
                      Revoke
                    </button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}
