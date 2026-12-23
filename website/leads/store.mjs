import { DatabaseSync } from "node:sqlite";
import { retentionDays } from "../scripts/contact.mjs";

const dayMs = 86_400_000;
const states = ["new", "contacted", "closed"];
const deliveryId = /^[a-z0-9][a-z0-9_.:-]{0,199}$/i;

function requireId(id) {
  if (typeof id !== "string" || !deliveryId.test(id)) throw new Error("A stable delivery ID is required.");
}

function requireField(value, name, maxLength) {
  if (typeof value !== "string" || !value.trim() || value.length > maxLength || value.includes("\0")) {
    throw new Error(`Invalid ${name}.`);
  }
}

export function openLeads(filename, configuredDays, { now = Date.now } = {}) {
  const days = retentionDays(configuredDays);
  if (days === null) throw new Error("Set the lead retention period before opening the tracker.");

  const db = new DatabaseSync(filename);
  try {
    db.exec(`
      PRAGMA busy_timeout = 5000;
      PRAGMA secure_delete = ON;
      CREATE TABLE IF NOT EXISTS leads (
        delivery_id TEXT PRIMARY KEY NOT NULL,
        name TEXT NOT NULL,
        email TEXT NOT NULL,
        message TEXT NOT NULL,
        state TEXT NOT NULL CHECK (state IN ('new', 'contacted', 'closed')),
        received_at INTEGER NOT NULL
      ) STRICT;
      CREATE INDEX IF NOT EXISTS leads_by_receipt ON leads (received_at);
    `);
    const insert = db.prepare(`
      INSERT INTO leads (delivery_id, name, email, message, state, received_at)
      VALUES (?, ?, ?, ?, 'new', ?) ON CONFLICT (delivery_id) DO NOTHING
    `);
    const list = db.prepare(`
      SELECT delivery_id AS id, name, email, message, state, received_at AS receivedAt
      FROM leads WHERE received_at > ? ORDER BY received_at, delivery_id
    `);
    const update = db.prepare("UPDATE leads SET state = ? WHERE delivery_id = ? AND received_at > ?");
    const remove = db.prepare("DELETE FROM leads WHERE received_at <= ?");
    const cutoff = () => now() - days * dayMs;

    return {
      record(id, submission) {
        requireId(id);
        const { name, email, message } = submission ?? {};
        requireField(name, "name", 256);
        requireField(email, "email", 254);
        requireField(message, "message", 16_384);
        if (!/^[^\s@]+@[^\s@]+$/.test(email)) throw new Error("Invalid email.");
        return insert.run(id, name, email, message, now()).changes === 1;
      },
      list() {
        return list.all(cutoff());
      },
      setState(id, state) {
        requireId(id);
        if (!states.includes(state)) throw new Error("State must be new, contacted or closed.");
        return update.run(state, id, cutoff()).changes === 1;
      },
      purge() {
        return remove.run(cutoff()).changes;
      },
      close() {
        db.close();
      },
    };
  } catch (error) {
    db.close();
    throw error;
  }
}
