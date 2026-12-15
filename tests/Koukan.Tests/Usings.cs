// テストどうしは DB と一時フォルダを分けるので、並べて流してよい
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
