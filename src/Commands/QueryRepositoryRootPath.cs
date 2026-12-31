using System.Threading.Tasks;

namespace SourceGit.Commands
{
    public class QueryRepositoryRootPath : Command
    {
        public QueryRepositoryRootPath(string path)
        {
            WorkingDirectory = path;
            Args = "rev-parse --show-toplevel";
        }

        public Result GetResult()
        {
            var rs = ReadToEnd();
            if (rs.IsSuccess && !string.IsNullOrWhiteSpace(rs.StdOut))
                rs.StdOut = FromGitPath(rs.StdOut.Trim());
            return rs;
        }

        public async Task<Result> GetResultAsync()
        {
            var rs = await ReadToEndAsync().ConfigureAwait(false);
            if (rs.IsSuccess && !string.IsNullOrWhiteSpace(rs.StdOut))
                rs.StdOut = FromGitPath(rs.StdOut.Trim());
            return rs;
        }
    }
}
