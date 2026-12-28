namespace Bifrost.Core.Helpers
{
    /// <summary>
    /// The same CRC32 the server and Jarvis use to compare pak files.
    /// </summary>
    public static class Crc32
    {
        private static readonly uint[] Table = MakeTable();

        public static uint HashFile(string path)
        {
            using FileStream stream = File.OpenRead(path);
            byte[] buffer = new byte[81920];
            uint crc = uint.MaxValue;
            int read;

            while ((read = stream.Read(buffer)) > 0)
            {
                for (int i = 0; i < read; i++)
                    crc = (crc >> 8) ^ Table[(crc ^ buffer[i]) & 0xFF];
            }

            return ~crc;
        }

        private static uint[] MakeTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint value = i;
                for (int bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320 : value >> 1;
                table[i] = value;
            }

            return table;
        }
    }
}
