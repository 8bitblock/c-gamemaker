#load "../support/grant-to-inventory.csx"
int choice = Inputs.Get<int>("item");
var selection = choice switch
{
    1 => (Name: "Coin", Id: "dda002e9-02b1-4208-82a5-cf059f3c79cf"),
    2 => (Name: "Gold Coin", Id: "196c112b-9923-4927-97cf-5d3773ae90ea"),
    3 => (Name: "Lockpick", Id: "b39d7a0d-e839-417b-880c-cf9b165d4e11"),
    4 => (Name: "Fiber Wire", Id: "1a11a060-358c-4054-98ec-d3491af1d7c6"),
    5 => (Name: "Crowbar", Id: "01ed6d15-e26e-4362-b1a6-363684a7d0fd"),
    6 => (Name: "Screwdriver", Id: "12cb6b51-a6dd-4bf5-9653-0ab727820cac"),
    7 => (Name: "Wrench", Id: "6adddf7e-6879-4d51-a7e2-6a25ffdca6ae"),
    8 => (Name: "Hammer", Id: "3c24c96a-557c-472a-9d71-1a235d7383a7"),
    9 => (Name: "Kitchen Knife", Id: "e17172cc-bf70-4df6-9828-d9856b1a24fd"),
    10 => (Name: "Emetic Rat Poison", Id: "8b37a3a8-8a20-4262-81c5-0fcd15f4bba9"),
    11 => (Name: "Modern Lethal Syringe", Id: "af9ad679-6a7c-4f8e-9700-ceb5e6887666"),
    12 => (Name: "Modern Emetic Syringe", Id: "1c50d6e0-11c8-4cbc-be05-f51a8e5013be"),
    13 => (Name: "Modern Sedative Syringe", Id: "c45e59f4-d8e1-4c37-b079-8b74b1fe9b24"),
    14 => (Name: "ICA Remote Explosive", Id: "7d0c107e-4279-4fda-a7e2-77359271cb9a"),
    15 => (Name: "Remote Breaching Charge", Id: "fc715a9a-3bf1-4768-bd67-0def61b92551"),
    16 => (Name: "Explosive Golf Ball", Id: "c95c55aa-34e5-42bd-bf27-32be3978b269"),
    _ => throw new InvalidOperationException("Choose an item from the inventory menu.")
};
await GrantToInventory(selection.Name, selection.Id);
