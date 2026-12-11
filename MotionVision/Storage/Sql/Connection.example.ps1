# Run in the same PowerShell session that will launch MotionVision.
$env:MOTIONVISION_SQL_CONNECTION_STRING = 'Server=sqlserver.example.local;Database=MotionVision;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;Connect Timeout=5'
