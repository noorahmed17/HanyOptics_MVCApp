namespace HanyOptics.Domain.Entities;

public class Prescription
{
    public int PrescriptionId { get; set; }
    public int ItemId { get; set; }

    public decimal? RightSphere { get; set; }
    public decimal? RightCylinder { get; set; }
    public int? RightAxis { get; set; }

    public decimal? LeftSphere { get; set; }
    public decimal? LeftCylinder { get; set; }
    public int? LeftAxis { get; set; }

    // The near (reading) values. Right/Left* above are distance; AddPower is the single
    // ADD figure the doctor writes for both eyes.
    public decimal? RightNearSphere { get; set; }
    public decimal? RightNearCylinder { get; set; }
    public int? RightNearAxis { get; set; }

    public decimal? LeftNearSphere { get; set; }
    public decimal? LeftNearCylinder { get; set; }
    public int? LeftNearAxis { get; set; }

    public decimal? Pd { get; set; }
    public decimal? NearPd { get; set; }
    public decimal? AddPower { get; set; }
    public string? Notes { get; set; }

    public OrderItem? OrderItem { get; set; }
}
