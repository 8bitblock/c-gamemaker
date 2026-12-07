#load "../support/grant-to-inventory.csx"
int choice = Inputs.Get<int>("gun");
var selection = choice switch
{
    1 => (Name: "ICA19", Id: "73875794-5a86-410e-84a4-1b5b2f7e5a54"),
    2 => (Name: "ICA19 Silverballer", Id: "e70adb5b-0646-4f88-bd4a-85bea7a2a654"),
    3 => (Name: "ICA19 Goldballer", Id: "028bcbf4-a0a3-42b5-beaf-163a777164e8"),
    4 => (Name: "Krugermeier 2-2", Id: "c8a09c31-a53e-436f-8421-a4dc4115f633"),
    5 => (Name: "Hackl 9S Covert", Id: "35efd6dc-0387-4b56-83f0-4e6609bac93f"),
    6 => (Name: "Kalmer 1 - Tranquilizer", Id: "26b5496d-9a8c-4059-9d69-d8712078a33c"),
    7 => (Name: "Sieker 1", Id: "351c144c-8687-426a-a6f0-c4abd7021062"),
    8 => (Name: "TAC-SMG", Id: "ba102d90-b8c9-47b9-97eb-b462344b46c3"),
    9 => (Name: "Shashka A33", Id: "6e4afb04-417e-4cfc-aaa2-43f3ecca9037"),
    10 => (Name: "Shashka A33 Covert", Id: "226c2548-53e0-4703-873c-366e2c38dc5f"),
    11 => (Name: "Bartoli 12G Short", Id: "0af419f5-e6d3-488d-b133-6ce0964b0770"),
    12 => (Name: "Sieger 300", Id: "54bba84c-6751-430e-b47d-e4b5ddf7a835"),
    _ => throw new InvalidOperationException("Choose a gun from the inventory menu.")
};
await GrantToInventory(selection.Name, selection.Id);
