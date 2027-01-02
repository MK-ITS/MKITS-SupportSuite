// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

import { create } from "@bufbuild/protobuf";
import { describe, expect, it } from "vitest";
import { SessionParticipantsSchema } from "../src/gen/mkits/v0/frame_pb";
import { participantsView } from "../src/participants";

const viewer = (viewerId: string, displayName: string, sameUser: boolean, permissions = ["view", "control"]) => ({ viewerId, displayName, sameUser, permissions });
const message = (controllerViewerId: string, ...participants: ReturnType<typeof viewer>[]) =>
  create(SessionParticipantsSchema, { sessionId: "s", controllerViewerId, participants });

describe("participantsView", () => {
  it("says once that a colleague took over", () => {
    const alone = participantsView(message("v1", viewer("v1", "Sam", true)), "v1", null);
    expect(alone).toMatchObject({ hasControl: true, canTakeControl: false, controller: null, others: [], takenOverBy: null });

    const ada = { name: "Ada", sameUser: false };
    const taken = participantsView(message("v2", viewer("v1", "Sam", true), viewer("v2", "Ada", false)), "v1", alone);
    expect(taken).toMatchObject({ hasControl: false, canTakeControl: true, controller: ada, others: [ada], takenOverBy: ada });

    const third = participantsView(message("v2", viewer("v1", "Sam", true), viewer("v2", "Ada", false), viewer("v3", "Sam", true)), "v1", taken);
    expect(third?.takenOverBy).toBeNull();
    expect(third?.others).toContainEqual({ name: "Sam", sameUser: true });
  });

  it("does not offer control without the permission", () => {
    const viewOnly = message("", viewer("v1", "Sam", true, ["view"]));
    expect(participantsView(viewOnly, "v1", null)).toMatchObject({ hasControl: false, canTakeControl: false, controller: null });
    expect(participantsView(viewOnly, "v9", null)).toBeNull(); // not about this viewer
  });
});
