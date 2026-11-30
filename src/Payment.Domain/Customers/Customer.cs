namespace Payment.Domain.Customers;

public sealed class Customer
{
    private Customer() { }

    public Customer(int id, int partnerId, string fullName, string email)
    {
        Id = id;
        PartnerId = partnerId;
        FullName = fullName;
        Email = email;
    }

    public int Id { get; private set; }

    public int PartnerId { get; private set; }

    public string FullName { get; private set; } = null!;

    public string Email { get; private set; } = null!;
}
