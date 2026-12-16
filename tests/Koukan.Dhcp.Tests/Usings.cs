// 偽のサーバと時計はテストごとに作るので、並べて流してよい
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
