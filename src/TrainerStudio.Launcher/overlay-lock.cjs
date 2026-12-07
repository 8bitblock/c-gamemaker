'use strict';
// Smallest panel a user can drag a locked overlay to. A small game client can still
// shrink it further temporarily; unlocking restores the normal panel minimum.
const LOCKED_MINIMUM = Object.freeze({ width: 280, height: 200 });
function validRect(rect) {
  return rect && ['x', 'y', 'width', 'height'].every(key => Number.isSafeInteger(rect[key])) &&
    rect.width > 0 && rect.height > 0 && rect.width <= 100000 && rect.height <= 100000 && Math.abs(rect.x) <= 1000000 && Math.abs(rect.y) <= 1000000;
}
function intersection(left, right) {
  if (!validRect(left) || !validRect(right)) return null;
  const x = Math.max(left.x, right.x), y = Math.max(left.y, right.y);
  const width = Math.min(left.x + left.width, right.x + right.width) - x;
  const height = Math.min(left.y + left.height, right.y + right.height) - y;
  return width > 0 && height > 0 ? { x, y, width, height } : null;
}
// An anchor measures the panel from the nearest horizontal and vertical edges of the
// game client, so a panel docked on the right stays on the right when the game window
// is resized or changes resolution. A panel outside the game starts at the top right.
function anchorFor(bounds, client) {
  if (!validRect(bounds) || !validRect(client)) return null;
  if (!intersection(bounds, client)) return { horizontal: 'right', x: 20, vertical: 'top', y: 60, width: bounds.width, height: bounds.height };
  const width = Math.min(bounds.width, client.width), height = Math.min(bounds.height, client.height);
  const x = Math.max(client.x, Math.min(bounds.x, client.x + client.width - width));
  const y = Math.max(client.y, Math.min(bounds.y, client.y + client.height - height));
  const left = x - client.x, right = client.x + client.width - x - width;
  const top = y - client.y, bottom = client.y + client.height - y - height;
  return { horizontal: right < left ? 'right' : 'left', x: Math.min(left, right),
    vertical: bottom < top ? 'bottom' : 'top', y: Math.min(top, bottom), width: bounds.width, height: bounds.height };
}
function lockedBounds(anchor, client, workArea) {
  const area = intersection(client, workArea);
  if (!area || !anchor || !validRect({ ...anchor, x: 0, y: 0 }) || !Number.isFinite(anchor.x) || !Number.isFinite(anchor.y)) return null;
  const width = Math.min(anchor.width, area.width), height = Math.min(anchor.height, area.height);
  const x = anchor.horizontal === 'right' ? client.x + client.width - anchor.x - width : client.x + anchor.x;
  const y = anchor.vertical === 'bottom' ? client.y + client.height - anchor.y - height : client.y + anchor.y;
  return { x: Math.round(Math.max(area.x, Math.min(x, area.x + area.width - width))),
    y: Math.round(Math.max(area.y, Math.min(y, area.y + area.height - height))), width, height };
}
// After the user drags or resizes a locked panel, measure it again from the game edges.
// A move keeps the preferred size (the panel may be temporarily shrunk by a small game).
function adjustedAnchor(previous, bounds, client, resized) {
  const anchor = anchorFor(bounds, client);
  if (!anchor) return previous || null;
  if (!resized && previous) return { ...anchor, width: previous.width, height: previous.height };
  return { ...anchor, width: Math.max(LOCKED_MINIMUM.width, anchor.width), height: Math.max(LOCKED_MINIMUM.height, anchor.height) };
}
function matchesAttachment(snapshot, attachment) {
  return snapshot && snapshot.trainerId === attachment.trainerId && snapshot.sessionId === attachment.sessionId &&
    snapshot.processId === attachment.processId && typeof snapshot.startTimeUtcTicks === 'string' && /^\d{1,19}$/.test(snapshot.startTimeUtcTicks);
}
module.exports = { validRect, anchorFor, lockedBounds, adjustedAnchor, matchesAttachment, LOCKED_MINIMUM };
