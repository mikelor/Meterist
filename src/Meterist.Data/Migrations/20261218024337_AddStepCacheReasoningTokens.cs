using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Meterist.Data.Migrations;

/// <inheritdoc />
public partial class AddStepCacheReasoningTokens : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "CacheReadInputTokens",
            table: "AssistantTurnSteps",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ReasoningOutputTokens",
            table: "AssistantTurnSteps",
            type: "INTEGER",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CacheReadInputTokens",
            table: "AssistantTurnSteps");

        migrationBuilder.DropColumn(
            name: "ReasoningOutputTokens",
            table: "AssistantTurnSteps");
    }
}
