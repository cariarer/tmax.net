import React from 'react';
import {
  cardEnvironment,
  currentOrderForCard,
  formatProgress,
  statusTone,
  type KitchenCard,
  type KitchenEnvFilter,
  type KitchenOrder,
} from '../../shared/kitchen-board';
import { pathsCaseInsensitive } from '../hooks/useKitchenBoard';
import type { KitchenSessions } from '../hooks/useKitchenSessions';

/** Tooltip for the progress line: the order, how far it is, and the active step's note. */
function orderTooltip(order: KitchenOrder, others: number): string {
  const lines = [order.title || order.goal || order.id];
  if (order.progress) lines.push(`${order.progress.completed} of ${order.progress.total} steps done`);
  if (order.workItemId) lines.push(`Work item ${order.workItemId}`);
  if (order.activeStep?.note) lines.push(order.activeStep.note);
  if (others > 0) lines.push(`${others} more open order${others === 1 ? '' : 's'} for this session`);
  return lines.join('\n');
}

/**
 * Küchenpass line of a Kitchen session card: `3/5 ▶ Umsetzen · needs-decision` plus the dev/release marker.
 * Renders nothing for other sessions, without a readable board, or when no order belongs to the card.
 */
export const KitchenCardLine: React.FC<{ kitchen: KitchenSessions; session: KitchenCard }> = ({ kitchen, session }) => {
  const current = kitchen.orders && session.kitchen
    ? currentOrderForCard(kitchen.orders, session, pathsCaseInsensitive())
    : null;
  const progress = current && formatProgress(current.order);
  if (!current || !progress) return null;

  const env = cardEnvironment(current.order, session);
  return (
    <div className={`ai-kitchen-order tone-${statusTone(current.order)}`} title={orderTooltip(current.order, current.others)}>
      <span className="ai-kitchen-order-progress">{progress}</span>
      {current.others > 0 && <span className="ai-kitchen-order-more">+{current.others}</span>}
      {env !== 'unknown' && <span className={`ai-kitchen-env ai-kitchen-env-${env}`}>{env}</span>}
    </div>
  );
};

const ENV_FILTERS: readonly KitchenEnvFilter[] = ['all', 'dev', 'release'];

/** dev/release filter for Kitchen cards, or a small hint when the Küchenpass cannot be read. */
export const KitchenBoardBar: React.FC<{ kitchen: KitchenSessions }> = ({ kitchen }) => {
  if (!kitchen.hasKitchenSessions) return null;
  if (kitchen.hint) return <div className="ai-kitchen-hint" title={kitchen.hint}>{kitchen.hint}</div>;
  if (!kitchen.orders) return null;
  return (
    <div className="ai-kitchen-filter" role="group" aria-label="Kitchen environment">
      <span className="ai-kitchen-filter-label">Kitchen</span>
      {ENV_FILTERS.map((value) => (
        <button
          key={value}
          className={`ai-kitchen-filter-btn${kitchen.filter === value ? ' active' : ''}`}
          onClick={() => kitchen.setFilter(value)}
        >
          {value}
        </button>
      ))}
    </div>
  );
};
