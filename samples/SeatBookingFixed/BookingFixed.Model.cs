using System.Diagnostics;
using System.Threading.Tasks;
using TlaCs;

public enum Seat { Free, Sold }

// The fix: check the seat again after the payment, in the same step that sells it.
[TlaModel(Callers = 2)]
public class BookingFixed
{
    Seat[] seats = new Seat[2];
    int ticketsIssued;

    public async Task BookAsync([Range(0, 1)] int seat)
    {
        if (seats[seat] != Seat.Free) return;
        await TakePaymentAsync();
        if (seats[seat] != Seat.Free) return;
        seats[seat] = Seat.Sold;
        ticketsIssued++;
        Debug.Assert(ticketsIssued == SoldSeats(), "a seat was sold twice");
    }

    int SoldSeats() => (seats[0] == Seat.Sold ? 1 : 0) + (seats[1] == Seat.Sold ? 1 : 0);

    [Stub] Task TakePaymentAsync() => Task.CompletedTask;
}
