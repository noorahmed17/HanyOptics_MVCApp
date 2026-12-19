namespace HanyOptics.BusinessLogic.Models;

public class CustomerLookupResult
{
    public bool Found { get; set; }

    // Whether the number is one step 1 will accept for a registered customer (a valid
    // Egyptian mobile that isn't the walk-in number). Lets the page word its hint from the
    // server's own rule instead of copying it into JavaScript.
    public bool Valid { get; set; }
    public int CustomerId { get; set; }
    public string? Name { get; set; }
    public string? Phone { get; set; }
    public string? Notes { get; set; }
}
