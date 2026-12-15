using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ordering.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class OrderBuyerSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 买家改为订单聚合内的历史快照：保留 buyer_id 列，移除到 user 表的外键与索引，
            // 增加下单时的买家名称列。
            migrationBuilder.DropForeignKey(
                name: "FK_ordering_order_user_buyer_id",
                table: "ordering_order");

            migrationBuilder.DropIndex(
                name: "IX_ordering_order_buyer_id",
                table: "ordering_order");

            migrationBuilder.AddColumn<string>(
                name: "buyer_name",
                table: "ordering_order",
                type: "varchar(255)",
                maxLength: 255,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "buyer_name",
                table: "ordering_order");

            migrationBuilder.CreateIndex(
                name: "IX_ordering_order_buyer_id",
                table: "ordering_order",
                column: "buyer_id");

            migrationBuilder.AddForeignKey(
                name: "FK_ordering_order_user_buyer_id",
                table: "ordering_order",
                column: "buyer_id",
                principalTable: "user",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
