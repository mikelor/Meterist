using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Meterist.Data.Migrations;

/// <inheritdoc />
public partial class AddAssistantTurns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AssistantTurns",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                TenantId = table.Column<string>(type: "TEXT", nullable: false),
                VendorId = table.Column<Guid>(type: "TEXT", nullable: false),
                TraceId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                LogInsertId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                SessionId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                AppId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                OccurredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                DurationMs = table.Column<long>(type: "INTEGER", nullable: true),
                UserId = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                UserEmail = table.Column<string>(type: "TEXT", maxLength: 320, nullable: true),
                SelectionMode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                RequestedModel = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                AuditModel = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                AnswerState = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                PromptText = table.Column<string>(type: "TEXT", nullable: true),
                PromptCharCount = table.Column<int>(type: "INTEGER", nullable: false),
                CallCount = table.Column<int>(type: "INTEGER", nullable: false),
                InputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                OutputTokens = table.Column<long>(type: "INTEGER", nullable: false),
                Traced = table.Column<bool>(type: "INTEGER", nullable: false),
                RunLabel = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AssistantTurns", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "AssistantTurnSteps",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Ordinal = table.Column<int>(type: "INTEGER", nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                DurationMs = table.Column<long>(type: "INTEGER", nullable: true),
                InputTokens = table.Column<long>(type: "INTEGER", nullable: true),
                OutputTokens = table.Column<long>(type: "INTEGER", nullable: true),
                TurnId = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AssistantTurnSteps", x => x.Id);
                table.ForeignKey(
                    name: "FK_AssistantTurnSteps_AssistantTurns_TurnId",
                    column: x => x.TurnId,
                    principalTable: "AssistantTurns",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AssistantTurns_TenantId_VendorId_OccurredAt",
            table: "AssistantTurns",
            columns: new[] { "TenantId", "VendorId", "OccurredAt" });

        migrationBuilder.CreateIndex(
            name: "IX_AssistantTurns_TenantId_VendorId_TraceId",
            table: "AssistantTurns",
            columns: new[] { "TenantId", "VendorId", "TraceId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AssistantTurnSteps_TurnId_Ordinal",
            table: "AssistantTurnSteps",
            columns: new[] { "TurnId", "Ordinal" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AssistantTurnSteps");

        migrationBuilder.DropTable(
            name: "AssistantTurns");
    }
}
