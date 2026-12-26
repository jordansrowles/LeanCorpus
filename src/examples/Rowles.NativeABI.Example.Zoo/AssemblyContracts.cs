using Rowles.NativeABI.Attributes;
using Rowles.NativeABI.Example.Zoo.Model;

[assembly: NativeLibrary("zoo")]
[assembly: NativeContract("zoo_invalid_pair", Owns = true)]
[assembly: NativeStatusMap(typeof(CageLockedException), 100, "cage_locked")]
[assembly: NativeProject(typeof(Animal), "zoo_animal")]
[assembly: NativeProject(typeof(Park), "zoo_park")]

[assembly: NativeProject(typeof(Box<int>), "zoo_int_box")]
[assembly: NativeProject(typeof(Ticket), "zoo_ticket")]
[assembly: NativeContract("zoo_ticket_alias", Owns = false)]
[assembly: NativeContract("zoo_ticket_get_fresh", Owns = true)]
[assembly: NativeProject(typeof(Feeding), "zoo_feed")]
[assembly: NativeContract("zoo_feed_duration", Meaning = "seconds")]
[assembly: NativeProject(typeof(Task<int>), "zoo_count", Only = [])]
[assembly: NativeContract("zoo_feed_count_async", Owns = false, Meaning = "free after completion")]
