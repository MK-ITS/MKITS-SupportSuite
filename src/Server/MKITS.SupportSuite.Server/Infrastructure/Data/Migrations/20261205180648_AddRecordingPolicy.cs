// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MKITS.SupportSuite.Server.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRecordingPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RecordingPolicy",
                table: "DeviceGroups",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1); // RecordingPolicy.Off for existing groups (0 is not a valid value)
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RecordingPolicy",
                table: "DeviceGroups");
        }
    }
}
