using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Meterist.Data.Migrations;

/// <inheritdoc />
public partial class AddTurnConversationAndFinishReason : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "FinishReason",
            table: "AssistantTurnSteps",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ConversationId",
            table: "AssistantTurns",
            type: "TEXT",
            maxLength: 128,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "FinishReason",
            table: "AssistantTurnSteps");

        migrationBuilder.DropColumn(
            name: "ConversationId",
            table: "AssistantTurns");
    }
}
