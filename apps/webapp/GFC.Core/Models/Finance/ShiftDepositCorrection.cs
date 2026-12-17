using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GFC.Core.Models.Finance
{
    public class ShiftDepositCorrection
    {
        [Key]
        public int Id { get; set; }

        public Guid? PosZReportId { get; set; }

        public DateTime ShiftDate { get; set; }

        [Required]
        [MaxLength(20)]
        public string Shift { get; set; } = "Day";

        [Column(TypeName = "decimal(18,2)")]
        public decimal? OriginalCashAmount { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal? CorrectedCashAmount { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal? OriginalLotteryEnvelopeAmount { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal? CorrectedLotteryEnvelopeAmount { get; set; }

        [Required]
        [MaxLength(100)]
        public string UpdatedBy { get; set; } = string.Empty;

        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
