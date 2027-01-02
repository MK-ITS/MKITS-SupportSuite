// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import type { Participant, SessionParticipants } from "./gen/mkits/v0/frame_pb";

/** Another supporter's viewer in the session; `sameUser`: another window of this supporter. */
export interface OtherViewer {
  name: string;
  sameUser: boolean;
}

/**
 * Who is in the session and who has mouse and keyboard, as seen by this viewer – the same as ParticipantsView in
 * Viewer.Core (C#). Only one viewer at a time has them: what the others click and type is dropped by the relay.
 */
export interface ParticipantsView {
  permissions: string[];
  hasControl: boolean;
  /** "Take over mouse and keyboard" makes sense. */
  canTakeControl: boolean;
  /** Who has them, if not this viewer; null if nobody does. */
  controller: OtherViewer | null;
  others: OtherViewer[];
  /** Set when this viewer just lost mouse and keyboard to somebody. */
  takenOverBy: OtherViewer | null;
}

const describe = (p: Participant): OtherViewer => ({ name: p.displayName, sameUser: p.sameUser });

/** What `message` says to the viewer `ownId`; null if it is not in it. */
export function participantsView(message: SessionParticipants, ownId: string, before: ParticipantsView | null): ParticipantsView | null {
  const own = message.participants.find((p) => p.viewerId === ownId);
  if (!own) {
    return null;
  }
  const others = message.participants.filter((p) => p !== own);
  const controlling = others.find((p) => p.viewerId === message.controllerViewerId);
  const controller = controlling ? describe(controlling) : null;
  const hasControl = message.controllerViewerId === ownId;
  return {
    permissions: [...own.permissions],
    hasControl,
    canTakeControl: !hasControl && own.permissions.includes("control"),
    controller,
    others: others.map(describe),
    takenOverBy: before?.hasControl ? controller : null,
  };
}
