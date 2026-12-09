// Küchenpass board for the Sessions tab. Mirrors the `kuechenpass.board.snapshot` v1 contract as the .NET backend
// forwards it (src/Tmax.Core/Kitchen/KpassBoardSnapshot.cs); null fields are omitted on the wire.

export type KitchenBoardStatus = 'ok' | 'unavailable' | 'incompatible';

export interface KitchenStep {
  index?: number;
  title?: string;
  /** Exactly as stored by the Küchenpass: pending, active, completed, blocked, needs-decision, failed, cancelled, … */
  status?: string;
  note?: string;
}

export interface KitchenOrder {
  id: string;
  goal?: string;
  title?: string;
  status?: string;
  /** dev | release | unknown */
  environment?: string;
  copilotSessionIds: string[];
  worktreePaths: string[];
  workItemId?: string;
  steps: KitchenStep[];
  activeStep?: KitchenStep;
  progress?: { completed: number; total: number };
  createdAt?: string;
  updatedAt?: string;
}

export interface KitchenBoard {
  status: KitchenBoardStatus;
  /** Hint text for unavailable / incompatible. */
  message?: string;
  generatedAt?: string;
  orders: KitchenOrder[];
}

export type KitchenEnvFilter = 'all' | 'dev' | 'release';

const BOARD_STATUSES: readonly string[] = ['ok', 'unavailable', 'incompatible'];

function stringList(value: unknown): string[] {
  return Array.isArray(value) ? value : [];
}

function toKitchenOrder(order: KitchenOrder): KitchenOrder {
  return {
    ...order,
    copilotSessionIds: stringList(order.copilotSessionIds),
    worktreePaths: stringList(order.worktreePaths),
    steps: Array.isArray(order.steps) ? order.steps : [],
  };
}

/** Defensive read of a backend payload; anything that is not a board yields null (treated as "no kitchen"). */
export function toKitchenBoard(raw: unknown): KitchenBoard | null {
  const board = raw as Partial<KitchenBoard> | null;
  if (!board || !BOARD_STATUSES.includes(board.status as string)) return null;
  const orders = (Array.isArray(board.orders) ? board.orders : [])
    .filter((o): o is KitchenOrder => !!o && typeof o.id === 'string')
    .map(toKitchenOrder);
  return { status: board.status as KitchenBoardStatus, message: board.message, generatedAt: board.generatedAt, orders };
}

/** The slice of a session card that order matching and filtering need. */
export interface KitchenCard {
  id: string;
  cwd?: string;
  kitchen?: boolean;
  kitchenMode?: 'dev' | 'release';
}

const FINISHED_STATUSES = new Set(['completed', 'cancelled']);

/**
 * Path identity for matching: `\` and `/` are the same, trailing separators do not matter, and the comparison is
 * case-insensitive on Windows only.
 */
export function normalizePath(path: string | undefined, caseInsensitive: boolean): string {
  const unified = (path ?? '').trim().replace(/\\/g, '/').replace(/\/+$/, '');
  return caseInsensitive ? unified.toLowerCase() : unified;
}

/**
 * Orders that belong to a session card: first by Copilot session id; only when none matches by id, by the card's
 * cwd against the orders' worktree paths.
 */
export function findOrdersForCard(orders: readonly KitchenOrder[], card: KitchenCard, caseInsensitive: boolean): KitchenOrder[] {
  const byId = orders.filter((o) => o.copilotSessionIds.includes(card.id));
  if (byId.length > 0) return byId;

  const cwd = normalizePath(card.cwd, caseInsensitive);
  if (!cwd) return [];
  return orders.filter((o) => o.worktreePaths.some((p) => normalizePath(p, caseInsensitive) === cwd));
}

function updatedAtMs(order: KitchenOrder): number {
  const ms = Date.parse(order.updatedAt ?? '');
  return Number.isNaN(ms) ? 0 : ms;
}

/** The order a card should show: unfinished ones first, then the most recently updated. */
export function pickCurrentOrder(orders: readonly KitchenOrder[]): KitchenOrder | undefined {
  const rank = (o: KitchenOrder) => (FINISHED_STATUSES.has(o.status ?? '') ? 0 : 1);
  return [...orders].sort((a, b) => rank(b) - rank(a) || updatedAtMs(b) - updatedAtMs(a))[0];
}

/** The order a card shows, and how many further unfinished orders belong to the same card. */
export function currentOrderForCard(
  orders: readonly KitchenOrder[],
  card: KitchenCard,
  caseInsensitive: boolean,
): { order: KitchenOrder; others: number } | null {
  const matching = findOrdersForCard(orders, card, caseInsensitive);
  const order = pickCurrentOrder(matching);
  if (!order) return null;
  const others = matching.filter((o) => o !== order && !FINISHED_STATUSES.has(o.status ?? '')).length;
  return { order, others };
}

/** Short hint for the Sessions tab when the Küchenpass cannot be read; undefined when there is nothing to say. */
export function boardHint(board: KitchenBoard | null): string | undefined {
  if (!board || board.status === 'ok') return undefined;
  const reason = board.message?.trim();
  const base = board.status === 'incompatible' ? 'Küchenpass board incompatible' : 'Küchenpass board unavailable';
  return reason ? `${base}: ${reason}` : base;
}

/**
 * `3/5 ▶ Umsetzen · needs-decision`: number of the active step out of all steps, its title and stored status.
 * Without an active step every step is done (`5/5 ✓`). Null when the order has no steps to report.
 */
export function formatProgress(order: KitchenOrder): string | null {
  const total = order.progress?.total ?? order.steps.length;
  if (total <= 0) return null;

  const active = order.activeStep;
  if (!active) return `${order.progress?.completed ?? total}/${total} ✓`;

  const position = active.index ?? (order.progress?.completed ?? 0) + 1;
  const title = active.title?.trim() || 'step';
  return `${position}/${total} ▶ ${title}${active.status ? ` · ${active.status}` : ''}`;
}

export type KitchenStatusTone = 'attention' | 'blocked' | 'done' | 'normal';

/** Subtle emphasis only: decisions needed and blocked/failed work stand out, everything else stays quiet. */
export function statusTone(order: KitchenOrder): KitchenStatusTone {
  const status = order.activeStep?.status ?? order.status;
  if (status === 'needs-decision') return 'attention';
  if (status === 'blocked' || status === 'failed') return 'blocked';
  if (!order.activeStep && order.status === 'completed') return 'done';
  return 'normal';
}

/** Environment of a card: what the order reports, else what the live kitchen announced. */
export function cardEnvironment(order: KitchenOrder | undefined, card: KitchenCard): 'dev' | 'release' | 'unknown' {
  const env = order?.environment === 'dev' || order?.environment === 'release' ? order.environment : card.kitchenMode;
  return env ?? 'unknown';
}

/** The dev/release filter only narrows kitchen cards; every other session stays visible. */
export function matchesEnvFilter(
  filter: KitchenEnvFilter,
  card: KitchenCard,
  orders: readonly KitchenOrder[],
  caseInsensitive: boolean,
): boolean {
  if (filter === 'all' || !card.kitchen) return true;
  const order = pickCurrentOrder(findOrdersForCard(orders, card, caseInsensitive));
  return cardEnvironment(order, card) === filter;
}
