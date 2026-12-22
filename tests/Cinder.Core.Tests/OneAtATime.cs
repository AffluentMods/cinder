// Many tests here clear every SQLite connection pool of the process before they delete their
// files. In parallel, that now and then closed a connection another test was about to use.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
