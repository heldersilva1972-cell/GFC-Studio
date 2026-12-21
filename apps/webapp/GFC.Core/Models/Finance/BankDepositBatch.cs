using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GFC.Core.Models.Finance
{
    public class BankDepositBatch
    {
        [Key]
        public int Id { get; set; }

        public DateTime DepositDate { get; set; }

        [MaxLength(100)]
        public string? Reference { get; set; }

        [MaxLength(500)]
        public string? Notes { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal TotalCashAmount { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal TotalLotteryAmount { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal TotalAmount { get; set; }

        [Required]
        [MaxLength(100)]
        public string CreatedBy { get; set; } = string.Empty;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public ICollection<BankDepositItem> Items { get; set; } = new List<BankDepositItem>();
    }

    public class BankDepositItem
    {
        [Key]
        public int Id { get; set; }

        public int BankDepositBatchId { get; set; }

        [ForeignKey(nameof(BankDepositBatchId))]
        public BankDepositBatch? BankDepositBatch { get; set; }

        public Guid? PosZReportId { get; set; }

        public DateTime ShiftDate { get; set; }

        [Required]
        [MaxLength(20)]
        public string Shift { get; set; } = "Day";

        [Required]
        [MaxLength(20)]
        public string DepositType { get; set; } = "Cash"; // "Cash" or "Lottery"

        [Column(TypeName = "decimal(18,2)")]
        public decimal Amount { get; set; }

        [MaxLength(100)]
        public string? Bartender { get; set; }

        [MaxLength(100)]
        public string? Terminal { get; set; }
    }
}
