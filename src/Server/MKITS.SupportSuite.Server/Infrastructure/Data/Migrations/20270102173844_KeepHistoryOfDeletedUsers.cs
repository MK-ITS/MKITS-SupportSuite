// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MKITS.SupportSuite.Server.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class KeepHistoryOfDeletedUsers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_EnrollmentTokens_AspNetUsers_CreatedByUserId",
                table: "EnrollmentTokens");

            migrationBuilder.DropForeignKey(
                name: "FK_Sessions_AspNetUsers_OwnerUserId",
                table: "Sessions");

            migrationBuilder.DropIndex(
                name: "IX_EnrollmentTokens_CreatedByUserId",
                table: "EnrollmentTokens");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_EnrollmentTokens_CreatedByUserId",
                table: "EnrollmentTokens",
                column: "CreatedByUserId");

            migrationBuilder.AddForeignKey(
                name: "FK_EnrollmentTokens_AspNetUsers_CreatedByUserId",
                table: "EnrollmentTokens",
                column: "CreatedByUserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Sessions_AspNetUsers_OwnerUserId",
                table: "Sessions",
                column: "OwnerUserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
