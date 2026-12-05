// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Server.Features.Identity;

namespace MKITS.SupportSuite.Server.Features.Recordings;

/// <summary>The still images of a recording for the player page (Admins only).</summary>
public static class RecordingEndpoints
{
    public static string StillUrl(Guid recordingId, long position) => $"/admin/recordings/{recordingId}/stills/{position}";

    public static IEndpointRouteBuilder MapRecordingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Viewing is audited once per player page (recording.viewed); the images it loads are not audited one by one.
        endpoints.MapGet("/admin/recordings/{id:guid}/stills/{position:long}", async (Guid id, long position, RecordingLibrary library, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await library.ReadStillAsync(id, position, context.RequestAborted).ConfigureAwait(false) is { } jpeg
                ? Results.File(jpeg, "image/jpeg")
                : Results.NotFound();
        }).RequireAuthorization(Policies.Admin);
        return endpoints;
    }
}
